using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.Crm.Sdk.Messages;
using Newtonsoft.Json.Linq;
using DataverseMcpMultiplexer.Mcp;

namespace DataverseMcpMultiplexer.Dataverse
{
    public sealed class WebApiResult
    {
        public int Status { get; set; }
        public string Reason { get; set; }
        public JObject Headers { get; set; }
        public JToken Body { get; set; }
        public string BodyText { get; set; }
        public string Url { get; set; }
    }

    public static class WebApiClient
    {
        public const string ApiVersion = "v9.2";
        private static readonly HttpClient Http = CreateHttp();

        private static readonly HashSet<string> BlockedHeaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "authorization", "host", "content-length", "cookie", "connection", "transfer-encoding", "mscrmcallerid", "callerobjectid", "proxy-authorization"
        };

        private static readonly string[] EchoedHeaders =
        {
            "OData-EntityId", "Location", "ETag", "Retry-After", "Content-Type", "x-ms-service-request-id", "OData-Version", "Preference-Applied"
        };

        private static HttpClient CreateHttp()
        {
            var c = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromMinutes(5) };
            return c;
        }

        /// <summary>Builds an absolute URL under {org}/api/data/v9.2/. Refuses anything that would send the token to another host.</summary>
        public static Uri BuildUrl(string orgBaseUrl, string path)
        {
            if (string.IsNullOrEmpty(orgBaseUrl)) throw new ToolException("Could not determine the organization URL for this connection.");
            if (string.IsNullOrWhiteSpace(path)) throw new ToolException("Argument 'path' is required, e.g. \"accounts?$top=5\" or \"WhoAmI\".");
            path = path.Trim();
            var q = path.IndexOf('?');
            var pathPart = q < 0 ? path : path.Substring(0, q);   // query values (e.g. $filter with a URL or "..") are harmless and allowed
            if (pathPart.Contains("://") || path.StartsWith("//") || pathPart.Contains("\\") || pathPart.Contains(".."))
                throw new ToolException("'path' must be a relative Web API path such as \"accounts?$top=5\" (no scheme, host, backslashes or '..').");

            path = path.TrimStart('/');
            if (!path.StartsWith("api/data/", StringComparison.OrdinalIgnoreCase))
                path = "api/data/" + ApiVersion + "/" + path;

            var baseUri = new Uri(orgBaseUrl.TrimEnd('/') + "/");
            var full = new Uri(baseUri, path);
            if (!string.Equals(full.Host, baseUri.Host, StringComparison.OrdinalIgnoreCase))
                throw new ToolException("Refusing to call a different host.");
            return full;
        }

        public static WebApiResult Send(ClientLease lease, string method, string path, JToken body, JObject extraHeaders, bool annotateReads = true)
        {
            var url = BuildUrl(lease.OrgBaseUrl, path);
            var result = SendOnce(lease, method, url, body, extraHeaders, annotateReads);
            if (result.Status == 401)
            {
                // Token may have expired: any SDK call makes the connector refresh it, then retry once.
                try { lease.Client.Execute(new WhoAmIRequest()); } catch { }
                result = SendOnce(lease, method, url, body, extraHeaders, annotateReads);
            }
            return result;
        }

        private static WebApiResult SendOnce(ClientLease lease, string method, Uri url, JToken body, JObject extraHeaders, bool annotateReads)
        {
            var token = lease.Client.CurrentAccessToken;
            if (string.IsNullOrEmpty(token))
                throw new ToolException("This connection type does not expose an access token, so the Web API cannot be used. Use the SDK-based tools (fetchxml_query, retrieve, execute_request, ...) instead.");

            var m = (method ?? "GET").Trim().ToUpperInvariant();
            using (var req = new HttpRequestMessage(new HttpMethod(m), url))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                req.Headers.Accept.ParseAdd("application/json");
                req.Headers.TryAddWithoutValidation("OData-MaxVersion", "4.0");
                req.Headers.TryAddWithoutValidation("OData-Version", "4.0");
                if (lease.Impersonation != null)
                    req.Headers.TryAddWithoutValidation("MSCRMCallerID", lease.Impersonation.UserId.ToString());

                var hasPrefer = false;
                if (extraHeaders != null)
                {
                    foreach (var p in extraHeaders.Properties())
                    {
                        if (BlockedHeaders.Contains(p.Name))
                            throw new ToolException("Header '" + p.Name + "' is managed by the multiplexer and cannot be set.");
                        if (p.Value == null || (p.Value.Type != JTokenType.String && p.Value.Type != JTokenType.Integer))
                            throw new ToolException("Header '" + p.Name + "' must have a string value, e.g. {\"Prefer\": \"return=representation\"}.");
                        if (string.Equals(p.Name, "Prefer", StringComparison.OrdinalIgnoreCase)) hasPrefer = true;
                        if (!req.Headers.TryAddWithoutValidation(p.Name, p.Value.ToString()))
                        {
                            if (req.Content == null) req.Content = new StringContent("");
                            req.Content.Headers.TryAddWithoutValidation(p.Name, p.Value.ToString());
                        }
                    }
                }
                if (!hasPrefer && annotateReads && (m == "GET"))
                    req.Headers.TryAddWithoutValidation("Prefer",
                        "odata.include-annotations=\"OData.Community.Display.V1.FormattedValue,Microsoft.Dynamics.CRM.lookuplogicalname\"");

                if (body != null && body.Type != JTokenType.Null && m != "GET" && m != "HEAD" && m != "DELETE")
                {
                    var content = new StringContent(body.Type == JTokenType.String ? (string)body : body.ToString(Newtonsoft.Json.Formatting.None),
                        Encoding.UTF8, "application/json");
                    if (req.Content != null && req.Content.Headers != null)
                        foreach (var h in req.Content.Headers) content.Headers.TryAddWithoutValidation(h.Key, h.Value);
                    req.Content = content;
                }

                using (var resp = Http.SendAsync(req).GetAwaiter().GetResult())
                {
                    var text = resp.Content == null ? "" : resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                    var headers = new JObject();
                    foreach (var name in EchoedHeaders)
                    {
                        IEnumerable<string> vals;
                        if (resp.Headers.TryGetValues(name, out vals) || (resp.Content != null && resp.Content.Headers.TryGetValues(name, out vals)))
                            headers[name] = string.Join(", ", vals);
                    }

                    JToken parsed = null;
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        try { parsed = JToken.Parse(text); } catch { parsed = null; }
                    }

                    return new WebApiResult
                    {
                        Status = (int)resp.StatusCode,
                        Reason = resp.ReasonPhrase,
                        Headers = headers,
                        Body = parsed,
                        BodyText = parsed == null ? text : null,
                        Url = url.ToString()
                    };
                }
            }
        }

        public static string ExtractError(WebApiResult r)
        {
            var err = r.Body == null ? null : r.Body["error"];
            if (err != null)
            {
                var code = (string)err["code"];
                var msg = (string)err["message"];
                return (code == null ? "" : code + ": ") + msg;
            }
            return r.BodyText ?? r.Reason;
        }
    }
}
