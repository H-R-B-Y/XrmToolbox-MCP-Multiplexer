using System;
using Newtonsoft.Json.Linq;

namespace DataverseMcpMultiplexer.Mcp
{
    public sealed class ToolResult
    {
        public const int MaxTextChars = 200 * 1024;

        public bool IsError { get; private set; }
        public string Text { get; private set; }
        public JObject Structured { get; private set; }

        public static ToolResult Ok(JObject data)
        {
            if (data == null) data = new JObject();
            var r = new ToolResult { IsError = false, Structured = data };
            var text = data.ToString(Newtonsoft.Json.Formatting.None);
            if (text.Length > MaxTextChars)
            {
                r.Text = text.Substring(0, MaxTextChars) +
                    "\n[TRUNCATED: response was " + text.Length + " chars, limit " + MaxTextChars +
                    ". Request fewer rows (maxRows/top), select fewer columns, or page through results.]";
                r.Structured = null;
            }
            else
            {
                r.Text = text;
            }
            return r;
        }

        public static ToolResult Error(string message)
        {
            return new ToolResult { IsError = true, Text = message ?? "Unknown error" };
        }

        public JObject ToMcp()
        {
            var o = new JObject
            {
                ["content"] = new JArray(new JObject { ["type"] = "text", ["text"] = Text }),
                ["isError"] = IsError
            };
            if (Structured != null) o["structuredContent"] = Structured;
            return o;
        }
    }

    public sealed class ToolException : Exception
    {
        public ToolException(string message) : base(message) { }
        public ToolException(string message, Exception inner) : base(message, inner) { }
    }
}
