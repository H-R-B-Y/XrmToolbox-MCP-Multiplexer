using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Metadata.Query;
using Newtonsoft.Json.Linq;
using DataverseMcpMultiplexer.Mcp;

namespace DataverseMcpMultiplexer.Dataverse
{
    /// <summary>Metadata retrieval with a 10-minute per-connection cache, plus trimmed JSON projections.</summary>
    public sealed class MetadataService
    {
        private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(10);

        private sealed class Cached { public DateTime AtUtc; public object Value; }
        private readonly ConcurrentDictionary<string, Cached> _cache = new ConcurrentDictionary<string, Cached>(StringComparer.OrdinalIgnoreCase);

        public void Invalidate(string connectionId)
        {
            foreach (var k in _cache.Keys.Where(k => k.StartsWith(connectionId + "|", StringComparison.OrdinalIgnoreCase)).ToList())
            {
                Cached c; _cache.TryRemove(k, out c);
            }
        }

        private T Get<T>(string key, bool refresh, Func<T> load) where T : class
        {
            Cached c;
            if (!refresh && _cache.TryGetValue(key, out c) && DateTime.UtcNow - c.AtUtc < Ttl) return (T)c.Value;
            var v = load();
            _cache[key] = new Cached { AtUtc = DateTime.UtcNow, Value = v };
            return v;
        }

        public IList<EntityMetadata> ListEntities(ClientLease lease, bool refresh)
        {
            return Get(lease.Connection.Id + "|entities", refresh, () =>
            {
                var q = new EntityQueryExpression
                {
                    Properties = new MetadataPropertiesExpression(
                        "LogicalName", "DisplayName", "EntitySetName", "PrimaryIdAttribute", "PrimaryNameAttribute",
                        "IsCustomEntity", "ObjectTypeCode", "OwnershipType", "IsIntersect", "IsPrivate", "IsActivity")
                };
                var resp = (RetrieveMetadataChangesResponse)lease.Client.Execute(new RetrieveMetadataChangesRequest { Query = q });
                return (IList<EntityMetadata>)resp.EntityMetadata.ToList();
            });
        }

        public EntityMetadata GetEntity(ClientLease lease, string logicalName, bool includeRelationships, bool refresh)
        {
            if (string.IsNullOrWhiteSpace(logicalName)) throw new ToolException("Argument 'entity' is required (logical name, e.g. \"account\").");
            var key = lease.Connection.Id + "|entity|" + logicalName.ToLowerInvariant() + "|" + (includeRelationships ? "rel" : "attr");
            return Get(key, refresh, () =>
            {
                var filters = EntityFilters.Entity | EntityFilters.Attributes | (includeRelationships ? EntityFilters.Relationships : 0);
                try
                {
                    var resp = (RetrieveEntityResponse)lease.Client.Execute(new RetrieveEntityRequest
                    {
                        LogicalName = logicalName.ToLowerInvariant(),
                        EntityFilters = filters,
                        RetrieveAsIfPublished = false
                    });
                    return resp.EntityMetadata;
                }
                catch (System.ServiceModel.FaultException ex)
                {
                    throw new ToolException("Entity '" + logicalName + "' was not found or metadata could not be read: " + ex.Message +
                        " Call get_metadata without 'entity' to list entity logical names.", ex);
                }
            });
        }

        public static string Label(Label l)
        {
            if (l == null) return null;
            if (l.UserLocalizedLabel != null) return l.UserLocalizedLabel.Label;
            return l.LocalizedLabels.Count > 0 ? l.LocalizedLabels[0].Label : null;
        }

        public static JObject EntitySummary(EntityMetadata m)
        {
            return new JObject
            {
                ["logicalName"] = m.LogicalName,
                ["displayName"] = Label(m.DisplayName),
                ["entitySetName"] = m.EntitySetName,
                ["primaryId"] = m.PrimaryIdAttribute,
                ["primaryName"] = m.PrimaryNameAttribute,
                ["custom"] = m.IsCustomEntity
            };
        }

        public static JObject EntityDetail(EntityMetadata m, bool attributes, bool relationships, bool optionSets)
        {
            var o = EntitySummary(m);
            o["ownership"] = m.OwnershipType == null ? null : m.OwnershipType.ToString();
            if (attributes && m.Attributes != null)
            {
                o["attributes"] = new JArray(m.Attributes
                    .Where(a => a.AttributeOf == null && a.AttributeType != AttributeTypeCode.Virtual || a.AttributeType == AttributeTypeCode.Virtual && a is MultiSelectPicklistAttributeMetadata)
                    .OrderBy(a => a.LogicalName, StringComparer.Ordinal)
                    .Select(a => (object)AttributeJson(a, optionSets)).ToArray());
            }
            if (relationships)
            {
                o["oneToMany"] = new JArray((m.OneToManyRelationships ?? new OneToManyRelationshipMetadata[0]).Select(r => (object)new JObject
                {
                    ["schemaName"] = r.SchemaName, ["referencingEntity"] = r.ReferencingEntity, ["referencingAttribute"] = r.ReferencingAttribute
                }).ToArray());
                o["manyToOne"] = new JArray((m.ManyToOneRelationships ?? new OneToManyRelationshipMetadata[0]).Select(r => (object)new JObject
                {
                    ["schemaName"] = r.SchemaName, ["referencedEntity"] = r.ReferencedEntity, ["referencingAttribute"] = r.ReferencingAttribute
                }).ToArray());
                o["manyToMany"] = new JArray((m.ManyToManyRelationships ?? new ManyToManyRelationshipMetadata[0]).Select(r => (object)new JObject
                {
                    ["schemaName"] = r.SchemaName, ["entity1"] = r.Entity1LogicalName, ["entity2"] = r.Entity2LogicalName, ["intersect"] = r.IntersectEntityName
                }).ToArray());
            }
            return o;
        }

        public static JObject AttributeJson(AttributeMetadata a, bool optionSets)
        {
            var o = new JObject
            {
                ["logicalName"] = a.LogicalName,
                ["displayName"] = Label(a.DisplayName),
                ["type"] = a.AttributeTypeName == null ? a.AttributeType.ToString() : a.AttributeTypeName.Value,
                ["required"] = a.RequiredLevel == null ? null : a.RequiredLevel.Value.ToString()
            };
            if (a.IsValidForCreate == false) o["createable"] = false;
            if (a.IsValidForUpdate == false) o["updateable"] = false;

            var lookup = a as LookupAttributeMetadata;
            if (lookup != null && lookup.Targets != null) o["targets"] = new JArray(lookup.Targets.Cast<object>().ToArray());
            var str = a as StringAttributeMetadata; if (str != null) o["maxLength"] = str.MaxLength;

            if (optionSets)
            {
                OptionSetMetadata os = null;
                var pl = a as EnumAttributeMetadata; if (pl != null) os = pl.OptionSet;
                var bo = a as BooleanAttributeMetadata;
                if (bo != null && bo.OptionSet != null)
                    o["options"] = new JArray(new[] { bo.OptionSet.FalseOption, bo.OptionSet.TrueOption }.Where(x => x != null)
                        .Select(x => (object)new JObject { ["value"] = x.Value, ["label"] = Label(x.Label) }).ToArray());
                else if (os != null)
                    o["options"] = new JArray(os.Options.Select(x => (object)new JObject { ["value"] = x.Value, ["label"] = Label(x.Label) }).ToArray());
            }
            return o;
        }
    }
}
