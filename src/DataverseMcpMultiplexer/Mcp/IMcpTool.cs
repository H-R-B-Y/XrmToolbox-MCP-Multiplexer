using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace DataverseMcpMultiplexer.Mcp
{
    public interface IMcpTool
    {
        string Name { get; }
        string Description { get; }
        JObject InputSchema { get; }
        ToolResult Execute(ToolContext context, JObject arguments);
    }

    public sealed class ToolContext
    {
        public McpSession Session { get; set; }
        public ToolServices Services { get; set; }
    }

    public sealed class ToolServices
    {
        private readonly Dictionary<Type, object> _items = new Dictionary<Type, object>();

        public ToolServices Add<T>(T instance) where T : class
        {
            _items[typeof(T)] = instance;
            return this;
        }

        public T Get<T>() where T : class
        {
            object o;
            if (_items.TryGetValue(typeof(T), out o)) return (T)o;
            throw new InvalidOperationException("Service not registered: " + typeof(T).Name);
        }
    }

    public interface IToolInvoker
    {
        ToolResult Invoke(IMcpTool tool, ToolContext context, JObject arguments);
    }

    public sealed class DirectToolInvoker : IToolInvoker
    {
        public ToolResult Invoke(IMcpTool tool, ToolContext context, JObject arguments)
        {
            return tool.Execute(context, arguments);
        }
    }

    public sealed class ToolRegistry
    {
        private readonly Dictionary<string, IMcpTool> _tools = new Dictionary<string, IMcpTool>(StringComparer.Ordinal);
        private readonly List<IMcpTool> _ordered = new List<IMcpTool>();

        public ToolRegistry Add(IMcpTool tool)
        {
            if (_tools.ContainsKey(tool.Name)) throw new InvalidOperationException("Duplicate tool: " + tool.Name);
            _tools[tool.Name] = tool;
            _ordered.Add(tool);
            return this;
        }

        public IMcpTool Find(string name)
        {
            IMcpTool t;
            return name != null && _tools.TryGetValue(name, out t) ? t : null;
        }

        public IReadOnlyList<IMcpTool> All { get { return _ordered; } }
    }

    public static class Schema
    {
        public static JObject Object(JObject properties, params string[] required)
        {
            var o = new JObject
            {
                ["type"] = "object",
                ["properties"] = properties,
                ["additionalProperties"] = false
            };
            if (required != null && required.Length > 0) o["required"] = new JArray(required.Cast<object>().ToArray());
            return o;
        }

        public static JObject Str(string description)
        {
            return new JObject { ["type"] = "string", ["description"] = description };
        }

        public const string LogicalNameNote =
            " Singular table logical name (e.g. 'account', 'workflow'), NOT the entity set name ('accounts') that odata_query takes.";

        public const string EntitySetNote =
            " Plural entity set name used in Web API URLs (e.g. 'accounts', 'workflows'), NOT the logical name ('account') that every other tool's 'entity' argument takes. get_metadata shows both.";

        /// <summary>An 'entity' argument: the table's logical name. Appends the naming note so agents don't confuse it with the entity set name.</summary>
        public static JObject EntityLogicalName(string description)
        {
            return Str(description + LogicalNameNote);
        }

        /// <summary>An 'entitySet' argument (odata_query only).</summary>
        public static JObject EntitySetName(string description)
        {
            return Str(description + EntitySetNote);
        }

        /// <summary>
        /// Null when every argument is declared by the schema (or the schema allows extras); otherwise an error message
        /// naming the unknown arguments and the valid ones, with a hint when 'entity' and 'entitySet' were confused.
        /// </summary>
        public static string CheckArguments(string toolName, JObject schema, JObject args)
        {
            if (schema == null || args == null) return null;
            var extra = schema["additionalProperties"];
            if (extra == null || extra.Type != JTokenType.Boolean || (bool)extra) return null;
            var props = schema["properties"] as JObject ?? new JObject();
            var unknown = args.Properties().Select(p => p.Name).Where(n => props[n] == null).ToList();
            if (unknown.Count == 0) return null;
            var msg = "Unknown argument" + (unknown.Count > 1 ? "s " : " ") + string.Join(", ", unknown.Select(n => "'" + n + "'")) +
                " for " + toolName + ". Valid arguments: " + string.Join(", ", props.Properties().Select(p => p.Name)) + ".";
            if (unknown.Contains("entitySet") && props["entity"] != null)
                msg += " This tool takes 'entity':" + LogicalNameNote;
            else if (unknown.Contains("entity") && props["entitySet"] != null)
                msg += " This tool takes 'entitySet':" + EntitySetNote;
            return msg;
        }

        public static JObject Int(string description, int? min = null, int? max = null)
        {
            var o = new JObject { ["type"] = "integer", ["description"] = description };
            if (min.HasValue) o["minimum"] = min.Value;
            if (max.HasValue) o["maximum"] = max.Value;
            return o;
        }

        public static JObject Bool(string description)
        {
            return new JObject { ["type"] = "boolean", ["description"] = description };
        }

        public static JObject Enum(string description, params string[] values)
        {
            return new JObject { ["type"] = "string", ["description"] = description, ["enum"] = new JArray(values.Cast<object>().ToArray()) };
        }

        public static JObject AnyObject(string description)
        {
            return new JObject { ["type"] = "object", ["description"] = description };
        }

        public static JObject Array(string description, JObject items = null)
        {
            var o = new JObject { ["type"] = "array", ["description"] = description };
            if (items != null) o["items"] = items;
            return o;
        }
    }

    public static class ArgExtensions
    {
        public static string Str(this JObject a, string name, bool required = false)
        {
            var t = a == null ? null : a[name];
            if (t == null || t.Type == JTokenType.Null)
            {
                if (required) throw new ToolException("Missing required argument '" + name + "'.");
                return null;
            }
            var s = t.Type == JTokenType.String ? (string)t : t.ToString();
            if (required && string.IsNullOrWhiteSpace(s)) throw new ToolException("Argument '" + name + "' must not be empty.");
            return s;
        }

        public static int? Int(this JObject a, string name)
        {
            var t = a == null ? null : a[name];
            if (t == null || t.Type == JTokenType.Null) return null;
            int v;
            if (t.Type == JTokenType.Integer || t.Type == JTokenType.Float) return (int)t;
            if (int.TryParse((string)t, out v)) return v;
            throw new ToolException("Argument '" + name + "' must be an integer.");
        }

        public static bool Bool(this JObject a, string name, bool defaultValue = false)
        {
            var t = a == null ? null : a[name];
            if (t == null || t.Type == JTokenType.Null) return defaultValue;
            if (t.Type == JTokenType.Boolean) return (bool)t;
            bool v;
            if (bool.TryParse((string)t, out v)) return v;
            throw new ToolException("Argument '" + name + "' must be true or false.");
        }

        public static JObject Obj(this JObject a, string name, bool required = false)
        {
            var t = a == null ? null : a[name];
            if (t == null || t.Type == JTokenType.Null)
            {
                if (required) throw new ToolException("Missing required argument '" + name + "'.");
                return null;
            }
            var o = t as JObject;
            if (o == null) throw new ToolException("Argument '" + name + "' must be a JSON object.");
            return o;
        }
    }
}
