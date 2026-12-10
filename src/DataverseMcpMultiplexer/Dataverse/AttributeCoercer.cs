using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Metadata;
using Newtonsoft.Json.Linq;
using DataverseMcpMultiplexer.Mcp;

namespace DataverseMcpMultiplexer.Dataverse
{
    /// <summary>Turns loosely-typed JSON attribute values into correctly typed SDK values, driven by entity metadata.</summary>
    public static class AttributeCoercer
    {
        public static Entity BuildEntity(EntityMetadata md, Guid id, JObject attributes, bool forCreate)
        {
            var e = new Entity(md.LogicalName);
            if (id != Guid.Empty) e.Id = id;
            foreach (var p in attributes.Properties())
            {
                var am = Find(md, p.Name);
                if (forCreate && am.IsValidForCreate == false)
                    throw new ToolException("Attribute '" + am.LogicalName + "' on '" + md.LogicalName + "' is not valid for create (read-only or system-managed).");
                if (!forCreate && am.IsValidForUpdate == false)
                    throw new ToolException("Attribute '" + am.LogicalName + "' on '" + md.LogicalName + "' is not valid for update (read-only or system-managed).");
                e[am.LogicalName] = Coerce(md, am, p.Value);
            }
            return e;
        }

        public static AttributeMetadata Find(EntityMetadata md, string name)
        {
            var am = md.Attributes.FirstOrDefault(a => string.Equals(a.LogicalName, name, StringComparison.OrdinalIgnoreCase));
            if (am != null) return am;
            var close = md.Attributes
                .Select(a => new { a.LogicalName, Score = ConnectionNameResolver.Score(a.LogicalName, name) })
                .Where(x => x.Score > 0).OrderByDescending(x => x.Score).Take(3).Select(x => x.LogicalName).ToList();
            throw new ToolException("Unknown attribute '" + name + "' on entity '" + md.LogicalName + "'." +
                (close.Count > 0 ? " Did you mean: " + string.Join(", ", close) + "?" : "") +
                " Use get_metadata with entity='" + md.LogicalName + "' to list attributes.");
        }

        public static object Coerce(EntityMetadata md, AttributeMetadata am, JToken v)
        {
            if (v == null || v.Type == JTokenType.Null) return null;
            var name = am.LogicalName;
            try
            {
                switch (am.AttributeType)
                {
                    case AttributeTypeCode.String:
                    case AttributeTypeCode.Memo:
                        return v.Type == JTokenType.String ? (string)v : v.ToString();
                    case AttributeTypeCode.Integer: return (int)v;
                    case AttributeTypeCode.BigInt: return (long)v;
                    case AttributeTypeCode.Double: return (double)v;
                    case AttributeTypeCode.Decimal: return (decimal)v;
                    case AttributeTypeCode.Money: return new Money((decimal)(v.Type == JTokenType.Object ? v["value"] : v));
                    case AttributeTypeCode.Boolean: return v.Type == JTokenType.String ? bool.Parse((string)v) : (bool)v;
                    case AttributeTypeCode.DateTime:
                        return v.Type == JTokenType.Date ? RecordJson.Utc((DateTime)v) : RecordJson.ParseUtc((string)v);
                    case AttributeTypeCode.Uniqueidentifier: return RecordJson.ParseGuid(v);
                    case AttributeTypeCode.Picklist:
                    case AttributeTypeCode.State:
                    case AttributeTypeCode.Status:
                        return new OptionSetValue(v.Type == JTokenType.Object ? (int)v["value"] : (int)v);
                    case AttributeTypeCode.Lookup:
                    case AttributeTypeCode.Customer:
                    case AttributeTypeCode.Owner:
                        return ToReference(am, v);
                    case AttributeTypeCode.EntityName: return (string)v;
                    case AttributeTypeCode.Virtual:
                        if (am is MultiSelectPicklistAttributeMetadata)
                        {
                            var arr = v as JArray;
                            if (arr == null) throw new ToolException("expects an array of integers");
                            return new OptionSetValueCollection(arr.Select(x => new OptionSetValue((int)x)).ToList());
                        }
                        throw new ToolException("virtual attribute type is not writable through this tool");
                    default:
                        throw new ToolException("attribute type " + am.AttributeType + " is not supported for writes; use execute_request or webapi_call");
                }
            }
            catch (ToolException ex)
            {
                throw new ToolException("Attribute '" + name + "' on '" + md.LogicalName + "': " + ex.Message);
            }
            catch (Exception ex) when (ex is FormatException || ex is InvalidCastException || ex is ArgumentException || ex is OverflowException)
            {
                throw new ToolException("Attribute '" + name + "' on '" + md.LogicalName + "' (" + am.AttributeType + "): could not convert " + v.ToString(Newtonsoft.Json.Formatting.None) + " (" + ex.Message + ")");
            }
        }

        private static EntityReference ToReference(AttributeMetadata am, JToken v)
        {
            var o = v as JObject;
            if (o != null)
            {
                var entity = (string)(o["entity"] ?? o["logicalName"]);
                var lk = am as LookupAttributeMetadata;
                if (string.IsNullOrEmpty(entity) && lk != null && lk.Targets != null && lk.Targets.Length == 1) entity = lk.Targets[0];
                if (string.IsNullOrEmpty(entity)) throw new ToolException("lookup objects need {\"entity\":\"<logical name>\",\"id\":\"<guid>\"}");
                return new EntityReference(entity, RecordJson.ParseGuid(o["id"]));
            }
            var lookup = am as LookupAttributeMetadata;
            if (lookup != null && lookup.Targets != null && lookup.Targets.Length == 1)
                return new EntityReference(lookup.Targets[0], RecordJson.ParseGuid(v));
            throw new ToolException("lookup values must be {\"entity\":\"<logical name>\",\"id\":\"<guid>\"}");
        }
    }
}
