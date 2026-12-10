using System;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DataverseMcpMultiplexer.Mcp
{
    public sealed class McpServer : IDisposable
    {
        private const int MaxBodyBytes = 4 * 1024 * 1024;

        private readonly McpHandler _handler;
        private readonly SessionStore _sessions;
        private readonly Func<string> _tokenProvider;
        private readonly Action<string> _log;
        private HttpListener _listener;
        private Thread _acceptThread;
        private volatile bool _running;
        private readonly object _startLock = new object();

        public event Action<string, string> RequestRejected; // (reason, remote)

        public bool IsRunning { get { return _running; } }
        public int Port { get; private set; }
        public string Url { get { return "http://127.0.0.1:" + Port + "/mcp"; } }

        public McpServer(McpHandler handler, SessionStore sessions, Func<string> tokenProvider, Action<string> log)
        {
            _handler = handler;
            _sessions = sessions;
            _tokenProvider = tokenProvider;
            _log = log ?? (s => { });
        }

        public void Start(int port)
        {
            lock (_startLock) { if (_running) throw new InvalidOperationException("Server already running."); }
            var listener = new HttpListener();
            // Loopback only: never "+" or "*".
            listener.Prefixes.Add("http://127.0.0.1:" + port + "/");
            try
            {
                listener.Start();
            }
            catch (HttpListenerException ex)
            {
                listener.Close();
                if (ex.ErrorCode == 5)
                    throw new InvalidOperationException("Access denied binding 127.0.0.1:" + port +
                        ". Run once from an elevated prompt: netsh http add urlacl url=http://127.0.0.1:" + port + "/ user=" +
                        Environment.UserDomainName + "\\" + Environment.UserName, ex);
                var msg = ex.Message ?? string.Empty;
                if (ex.ErrorCode == 183 || ex.ErrorCode == 32 || ex.ErrorCode == 98 ||
                    msg.IndexOf("conflict", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    msg.IndexOf("in use", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    msg.IndexOf("already", StringComparison.OrdinalIgnoreCase) >= 0)
                    throw new InvalidOperationException("Port " + port + " is already in use. Choose another port.", ex);
                throw new InvalidOperationException("Could not start listener on port " + port + ": " + ex.Message, ex);
            }

            lock (_startLock)
            {
                _listener = listener;
                Port = port;
                _running = true;
                // Each accept thread is bound to its own listener so a quick Stop()/Start() can never leave two loops on one listener.
                _acceptThread = new Thread(() => AcceptLoop(listener)) { IsBackground = true, Name = "DataverseMcpMultiplexer-Accept" };
                _acceptThread.Start();
            }
            _log("Listening on " + Url);
        }

        public void Stop()
        {
            HttpListener l;
            lock (_startLock)
            {
                if (!_running && _listener == null) return;
                _running = false;
                l = _listener;
                _listener = null;
            }
            try { if (l != null) { l.Stop(); l.Close(); } } catch { }
            _sessions.Clear();
            _log("Stopped");
        }

        public void Dispose() { Stop(); }

        private void AcceptLoop(HttpListener listener)
        {
            while (_running && ReferenceEquals(_listener, listener))
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = listener.GetContext();
                }
                catch
                {
                    if (!_running || !listener.IsListening) return;
                    Thread.Sleep(50); // avoid a hot spin on a persistent accept error
                    continue;
                }
                Task.Run(() => HandleSafe(ctx));
            }
        }

        private void HandleSafe(HttpListenerContext ctx)
        {
            try { HandleRequest(ctx); }
            catch (Exception ex)
            {
                _log("Request error: " + ex.Message);
                try { Respond(ctx, 500, "{\"error\":\"Internal server error\"}", null); } catch { }
            }
        }

        private void HandleRequest(HttpListenerContext ctx)
        {
            var req = ctx.Request;
            var remote = req.RemoteEndPoint == null ? "?" : req.RemoteEndPoint.ToString();

            if (!LocalhostGuard.IsLocalHostHeader(req.Headers["Host"]) ||
                !LocalhostGuard.IsOriginAllowed(req.Headers["Origin"]))
            {
                Reject(ctx, 403, "Forbidden: non-local Host/Origin", remote);
                return;
            }

            // Unknown paths (notably /.well-known/oauth-*) get a plain 404 so clients do not start an OAuth flow off our 401.
            var path = req.Url.AbsolutePath.TrimEnd('/');
            if (!string.Equals(path, "/mcp", StringComparison.OrdinalIgnoreCase))
            {
                Respond(ctx, 404, "{\"error\":\"Not found. Use /mcp\"}", null);
                return;
            }

            if (!LocalhostGuard.TokenMatches(req.Headers["Authorization"], _tokenProvider()))
            {
                ctx.Response.AddHeader("WWW-Authenticate", "Bearer");
                Reject(ctx, 401, "Unauthorized: missing or invalid bearer token", remote);
                return;
            }

            if (req.HttpMethod == "GET")
            {
                ctx.Response.AddHeader("Allow", "POST, DELETE");
                Respond(ctx, 405, "{\"error\":\"This server does not offer an SSE stream. Use POST.\"}", null);
                return;
            }

            if (req.HttpMethod == "DELETE")
            {
                var sid = req.Headers["Mcp-Session-Id"];
                if (string.IsNullOrEmpty(sid)) { Respond(ctx, 400, "{\"error\":\"Missing Mcp-Session-Id header\"}", null); return; }
                var removed = _sessions.Remove(sid);
                Respond(ctx, removed ? 200 : 404, removed ? "{}" : "{\"error\":\"Unknown session\"}", null);
                return;
            }

            if (req.HttpMethod != "POST")
            {
                ctx.Response.AddHeader("Allow", "POST, DELETE");
                Respond(ctx, 405, "{\"error\":\"Method not allowed\"}", null);
                return;
            }

            string body;
            if (!TryReadBody(req, out body))
            {
                Respond(ctx, 413, "{\"error\":\"Request body too large\"}", null);
                return;
            }

            var result = _handler.Handle(body, req.Headers["Mcp-Session-Id"]);
            Respond(ctx, result.Status, result.Body, result.SessionId);
        }

        private static bool TryReadBody(HttpListenerRequest req, out string body)
        {
            body = null;
            if (req.ContentLength64 > MaxBodyBytes) return false;
            using (var ms = new MemoryStream())
            {
                var buf = new byte[8192];
                int n;
                while ((n = req.InputStream.Read(buf, 0, buf.Length)) > 0)
                {
                    ms.Write(buf, 0, n);
                    if (ms.Length > MaxBodyBytes) return false;
                }
                body = new UTF8Encoding(false).GetString(ms.GetBuffer(), 0, (int)ms.Length);
            }
            return true;
        }

        private void Reject(HttpListenerContext ctx, int status, string message, string remote)
        {
            var h = RequestRejected; if (h != null) h(message, remote);
            Respond(ctx, status, "{\"error\":\"" + message + "\"}", null);
        }

        private static void Respond(HttpListenerContext ctx, int status, string body, string sessionId)
        {
            var res = ctx.Response;
            res.StatusCode = status;
            if (!string.IsNullOrEmpty(sessionId)) res.AddHeader("Mcp-Session-Id", sessionId);
            if (string.IsNullOrEmpty(body))
            {
                res.ContentLength64 = 0;
            }
            else
            {
                var bytes = new UTF8Encoding(false).GetBytes(body);
                res.ContentType = "application/json; charset=utf-8";
                res.ContentLength64 = bytes.Length;
                res.OutputStream.Write(bytes, 0, bytes.Length);
            }
            res.OutputStream.Close();
        }
    }
}
