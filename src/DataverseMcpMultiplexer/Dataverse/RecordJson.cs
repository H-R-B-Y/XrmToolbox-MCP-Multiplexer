using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xrm.Sdk;
using Newtonsoft.Json.Linq;
using DataverseMcpMultiplexer.Mcp;

namespace DataverseMcpMultiplexer.Dataverse
{
    /// <summary>SDK object model to/from JSON. Raw values in "attributes", human-readable labels in "formatted".</summary>
    public static class RecordJson
    {
        public static JObject ToJson(Entity e, IEnumerable<string> onlyAttributes = null)
        {
            var only = onlyAttributes == null ? null : new HashSet<string>(onlyAttributes, StringComparer.OrdinalIgnoreCase);
            var attrs = new JObject();
            foreach (var kv in e.Attributes.OrderBy(k => k.Key, StringComparer.Ordinal))
            {
                if (only != null && !only.Contains(kv.Key)) continue;
                attrs[kv.Key] = ValueToJson(kv.Value);
            }
            var formatted = new JObject();
            foreach (var kv in e.FormattedValues.OrderBy(k => k.Key, StringComparer.Ordinal))
            {
                if (only != null && !only.Contains(kv.Key)) continue;
                formatted[kv.Key] = kv.Value;
            }
            var o = new JObject
            {
                ["entity"] = e.LogicalName,
                ["id"] = e.Id == Guid.Empty ? null : e.Id.ToString(),
                ["attributes"] = attrs
            };
            if (formatted.Count > 0) o["formatted"] = formatted;
            return o;
        }

        public static JArray ToJson(IEnumerable<Entity> entities)
        {
            return new JArray(entities.Select(x => (object)ToJson(x)).ToArray());
        }

        public static JToken ValueToJson(object v)
        {
            if (v == null) return JValue.CreateNull();
            var aliased = v as AliasedValue;
            if (aliased != null) return ValueToJson(aliased.Value);
            var er = v as EntityReference;
            if (er != null)
            {
                var o = new JObject { ["entity"] = er.LogicalName, ["id"] = er.Id.ToString() };
                if (!string.IsNullOrEmpty(er.Name)) o["name"] = er.Name;
                return o;
            }
            var osv = v as OptionSetValue; if (osv != null) return osv.Value;
            var money = v as Money; if (money != null) return money.Value;
            var coll = v as OptionSetValueCollection; if (coll != null) return new JArray(coll.Select(c => (object)c.Value).ToArray());
            var bmp = v as BooleanManagedProperty; if (bmp != null) return bmp.Value;
            var ent = v as Entity; if (ent != null) return ToJson(ent);
            var ec = v as EntityCollection; if (ec != null) return ToJson(ec.Entities);
            if (v is DateTime) return Utc((DateTime)v).ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
            if (v is Guid) return v.ToString();
            if (v is byte[]) return "<binary " + ((byte[])v).Length + " bytes>";
            if (v is string || v is bool || v is int || v is long || v is double || v is decimal || v is float || v is short || v is byte)
                return new JValue(v);
            var dict = v as IDictionary;
            if (dict != null)
            {
                var d = new JObject();
                foreach (DictionaryEntry de in dict) d[Convert.ToString(de.Key)] = ValueToJson(de.Value);
                return d;
            }
            var list = v as IEnumerable;
            if (list != null) return new JArray(list.Cast<object>().Select(x => (object)ValueToJson(x)).ToArray());
            return v.ToString();
        }

        /// <summary>
        /// Converts JSON supplied for SDK message parameters. Plain JSON maps to string/int/double/bool/null;
        /// typed wrappers {"$type":"EntityReference"|"Guid"|"OptionSetValue"|"Money"|"DateTime"|"Entity"|"EntityCollection",...} give exact types.
        /// </summary>
        public static object FromTypedJson(JToken t)
        {
            if (t == null || t.Type == JTokenType.Null) return null;
            switch (t.Type)
            {
                case JTokenType.String: return (string)t;
                case JTokenType.Boolean: return (bool)t;
                case JTokenType.Integer:
                    var l = (long)t; return l >= int.MinValue && l <= int.MaxValue ? (object)(int)l : l;
                case JTokenType.Float: return (double)t;
                case JTokenType.Date: return Utc((DateTime)t);
                case JTokenType.Array: return ((JArray)t).Select(FromTypedJson).ToArray();
                case JTokenType.Object:
                    var o = (JObject)t;
                    var type = (string)o["$type"];
                    if (type == null) throw new ToolException("Object values need a \"$type\" (EntityReference, Guid, OptionSetValue, Money, DateTime, Entity, EntityCollection).");
                    switch (type.ToLowerInvariant())
                    {
                        case "entityreference": return new EntityReference((string)(o["entity"] ?? o["logicalName"]), ParseGuid(o["id"]));
                        case "guid": return ParseGuid(o["value"]);
                        case "optionsetvalue": return new OptionSetValue(Required<int>(o, "value", type));
                        case "money": return new Money(Required<decimal>(o, "value", type));
                        case "datetime": return ParseUtc(Required<string>(o, "value", type));
                        case "entity":
                            var e = new Entity((string)(o["entity"] ?? o["logicalName"]));
                            if (o["id"] != null) e.Id = ParseGuid(o["id"]);
                            var attrs = o["attributes"] as JObject;
                            if (attrs != null) foreach (var p in attrs.Properties()) e[p.Name] = FromTypedJson(p.Value);
                            return e;
                        case "entitycollection":
                            var ec = new EntityCollection();
                            foreach (var item in (JArray)o["entities"]) ec.Entities.Add((Entity)FromTypedJson(item));
                            ec.EntityName = (string)o["entity"];
                            return ec;
                        default: throw new ToolException("Unknown $type '" + type + "'.");
                    }
                default: return t.ToString();
            }
        }

        /// <summary>Unspecified kind is treated as UTC (Dataverse values and zone-less input), not as machine-local time.</summary>
        public static DateTime Utc(DateTime d)
        {
            if (d.Kind == DateTimeKind.Unspecified) return DateTime.SpecifyKind(d, DateTimeKind.Utc);
            return d.ToUniversalTime();
        }

        /// <summary>Reads a field of a {"$type":...} wrapper, turning a missing or wrongly typed field into a readable ToolException.</summary>
        private static T Required<T>(JObject o, string field, string type)
        {
            var t = o[field];
            if (t == null || t.Type == JTokenType.Null)
                throw new ToolException("{\"$type\":\"" + type + "\"} needs a \"" + field + "\" field.");
            try { return t.ToObject<T>(); }
            catch (Exception) { throw new ToolException("{\"$type\":\"" + type + "\"}: \"" + field + "\" has the wrong type (" + t.Type + ")."); }
        }

        public static DateTime ParseUtc(string s)
        {
            return DateTime.Parse(s, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal);
        }

        public static Guid ParseGuid(JToken t)
        {
            Guid g;
            if (t != null && Guid.TryParse((string)t, out g)) return g;
            throw new ToolException("Expected a GUID but got '" + (t == null ? "null" : t.ToString()) + "'.");
        }

        public static Guid ParseGuid(string s, string argName)
        {
            Guid g;
            if (Guid.TryParse(s, out g)) return g;
            throw new ToolException("Argument '" + argName + "' must be a GUID.");
        }
    }
}
