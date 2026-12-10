using System;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace DataverseMcpMultiplexer.Mcp
{
    public sealed class HandlerResponse
    {
        public int Status { get; set; }
        public string Body { get; set; }
        public string SessionId { get; set; }

        public static HandlerResponse Accepted() { return new HandlerResponse { Status = 202 }; }
        public static HandlerResponse Json(JToken body, string sessionId = null)
        {
            return new HandlerResponse { Status = 200, Body = body.ToString(Formatting.None), SessionId = sessionId };
        }
        public static HandlerResponse Http(int status, string message)
        {
            return new HandlerResponse
            {
                Status = status,
                Body = new JObject { ["error"] = message }.ToString(Formatting.None)
            };
        }
    }

    /// <summary>Transport-independent MCP JSON-RPC 2.0 handler (Streamable HTTP, JSON responses only).</summary>
    public sealed class McpHandler
    {
        public const string LatestProtocol = "2025-06-18";
        private static readonly string[] SupportedProtocols = { "2025-06-18", "2025-03-26", "2024-11-05" };

        private readonly ToolRegistry _tools;
        private readonly SessionStore _sessions;
        private readonly ToolServices _services;
        private readonly IToolInvoker _invoker;
        private readonly string _serverName;
        private readonly string _serverVersion;
        private readonly string _instructions;

        public McpHandler(ToolRegistry tools, SessionStore sessions, ToolServices services, IToolInvoker invoker,
            string serverName, string serverVersion, string instructions)
        {
            _tools = tools;
            _sessions = sessions;
            _services = services;
            _invoker = invoker ?? new DirectToolInvoker();
            _serverName = serverName;
            _serverVersion = serverVersion;
            _instructions = instructions;
        }

        public HandlerResponse Handle(string body, string sessionHeader)
        {
            JToken parsed;
            try
            {
                parsed = JToken.Parse(body);
            }
            catch (JsonException)
            {
                return HandlerResponse.Json(Error(null, -32700, "Parse error"));
            }

            var batch = parsed as JArray;
            if (batch != null)
            {
                if (batch.Count == 0) return HandlerResponse.Json(Error(null, -32600, "Invalid Request: empty batch"));
                var responses = new JArray();
                string sid = null;
                foreach (var item in batch)
                {
                    var r = HandleOne(item as JObject, sessionHeader);
                    if (r.SessionId != null) sid = r.SessionId;
                    if (r.Body != null) responses.Add(JToken.Parse(r.Body));
                }
                if (responses.Count == 0) return HandlerResponse.Accepted();
                return HandlerResponse.Json(responses, sid);
            }
            return HandleOne(parsed as JObject, sessionHeader);
        }

        private HandlerResponse HandleOne(JObject msg, string sessionHeader)
        {
            try { return HandleOneCore(msg, sessionHeader); }
            catch (Exception ex)
            {
                // Malformed shapes (e.g. non-string method) must yield a JSON-RPC error, never a bare HTTP 500.
                return HandlerResponse.Json(Error(null, -32600, "Invalid Request: " + ex.Message));
            }
        }

        private HandlerResponse HandleOneCore(JObject msg, string sessionHeader)
        {
            if (msg == null) return HandlerResponse.Json(Error(null, -32600, "Invalid Request"));

            var methodToken = msg["method"];
            if (methodToken != null && methodToken.Type != JTokenType.String)
                return HandlerResponse.Json(Error(null, -32600, "Invalid Request: method must be a string"));
            var method = (string)methodToken;
            var idToken = msg["id"];
            var isRequest = idToken != null && idToken.Type != JTokenType.Null;

            // Responses from the client to server-initiated requests: we send none, so just acknowledge.
            if (method == null && (msg["result"] != null || msg["error"] != null)) return HandlerResponse.Accepted();
            if (method == null) return isRequest ? HandlerResponse.Json(Error(idToken, -32600, "Invalid Request")) : HandlerResponse.Accepted();

            var prms = msg["params"] as JObject ?? new JObject();

            if (method == "initialize")
            {
                if (!isRequest) return HandlerResponse.Json(Error(null, -32600, "initialize must be a request"));
                return Initialize(idToken, prms);
            }

            // ping is allowed before initialize (lifecycle spec) and needs no session.
            if (method == "ping" && isRequest && string.IsNullOrEmpty(sessionHeader)) return HandlerResponse.Json(Result(idToken, new JObject()));

            McpSession session = _sessions.Get(sessionHeader);
            if (session == null)
            {
                if (string.IsNullOrEmpty(sessionHeader))
                    return HandlerResponse.Http(400, "Missing Mcp-Session-Id header. Send initialize first.");
                return HandlerResponse.Http(404, "Unknown or expired session. Send initialize again.");
            }

            if (!isRequest)
            {
                // Notifications (notifications/initialized, notifications/cancelled, ...)
                return HandlerResponse.Accepted();
            }

            try
            {
                switch (method)
                {
                    case "ping":
                        return HandlerResponse.Json(Result(idToken, new JObject()));
                    case "tools/list":
                        return HandlerResponse.Json(Result(idToken, ListTools()));
                    case "tools/call":
                        return CallTool(idToken, prms, session);
                    case "resources/list":
                        return HandlerResponse.Json(Result(idToken, new JObject { ["resources"] = new JArray() }));
                    case "prompts/list":
                        return HandlerResponse.Json(Result(idToken, new JObject { ["prompts"] = new JArray() }));
                    default:
                        return HandlerResponse.Json(Error(idToken, -32601, "Method not found: " + method));
                }
            }
            catch (Exception ex)
            {
                return HandlerResponse.Json(Error(idToken, -32603, "Internal error: " + ex.Message));
            }
        }

        private HandlerResponse Initialize(JToken id, JObject prms)
        {
            var requested = prms.Value<string>("protocolVersion");
            var negotiated = requested != null && SupportedProtocols.Contains(requested) ? requested : LatestProtocol;

            var session = _sessions.Create();
            session.ProtocolVersion = negotiated;
            var clientInfo = prms["clientInfo"] as JObject;
            if (clientInfo != null)
            {
                session.ClientName = clientInfo.Value<string>("name");
                session.ClientVersion = clientInfo.Value<string>("version");
            }

            var result = new JObject
            {
                ["protocolVersion"] = negotiated,
                ["capabilities"] = new JObject { ["tools"] = new JObject { ["listChanged"] = false } },
                ["serverInfo"] = new JObject { ["name"] = _serverName, ["version"] = _serverVersion }
            };
            if (!string.IsNullOrEmpty(_instructions)) result["instructions"] = _instructions;
            return HandlerResponse.Json(Result(id, result), session.Id);
        }

        private JObject ListTools()
        {
            var arr = new JArray();
            foreach (var t in _tools.All)
            {
                arr.Add(new JObject
                {
                    ["name"] = t.Name,
                    ["description"] = t.Description,
                    ["inputSchema"] = t.InputSchema
                });
            }
            return new JObject { ["tools"] = arr };
        }

        private HandlerResponse CallTool(JToken id, JObject prms, McpSession session)
        {
            var nameToken = prms["name"];
            if (nameToken == null || nameToken.Type != JTokenType.String) return HandlerResponse.Json(Error(id, -32602, "Invalid params: 'name' must be a string"));
            var name = (string)nameToken;
            var tool = _tools.Find(name);
            if (tool == null) return HandlerResponse.Json(Error(id, -32602, "Unknown tool: " + name));

            if (prms["arguments"] != null && prms["arguments"].Type != JTokenType.Null && !(prms["arguments"] is JObject))
                return HandlerResponse.Json(Error(id, -32602, "Invalid params: 'arguments' must be an object"));
            var args = prms["arguments"] as JObject ?? new JObject();
            var ctx = new ToolContext { Session = session, Services = _services };

            ToolResult result;
            try
            {
                // Refuse undeclared arguments up front: a misnamed argument (e.g. entitySet vs entity) would otherwise
                // surface as a confusing "missing required argument" or be silently ignored.
                var bad = Schema.CheckArguments(tool.Name, tool.InputSchema, args);
                result = bad != null ? ToolResult.Error(bad) : _invoker.Invoke(tool, ctx, args);
            }
            catch (ToolException ex)
            {
                result = ToolResult.Error(ex.Message);
            }
            catch (Exception ex)
            {
                result = ToolResult.Error(tool.Name + " failed: " + ex.GetType().Name + ": " + ex.Message);
            }
            return HandlerResponse.Json(Result(id, result.ToMcp()));
        }

        private static JObject Result(JToken id, JToken result)
        {
            return new JObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };
        }

        private static JObject Error(JToken id, int code, string message)
        {
            return new JObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id ?? JValue.CreateNull(),
                ["error"] = new JObject { ["code"] = code, ["message"] = message }
            };
        }
    }
}
