using System;
using System.IO;
using System.Xml;
using System.Xml.Linq;

namespace DataverseMcpMultiplexer.Tools.Pure
{
    public sealed class SolutionManifestInfo
    {
        public string UniqueName;
        public string Version;
        public bool Managed;
        public string FriendlyName;
        public string PublisherUniqueName;
        public string PublisherFriendlyName;
    }

    public static class SolutionXml
    {
        /// <summary>Parses solution.xml (ImportExportXml/SolutionManifest). Throws FormatException when unusable.</summary>
        public static SolutionManifestInfo Parse(string xml)
        {
            XDocument doc;
            try
            {
                var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
                using (var r = XmlReader.Create(new StringReader(xml.TrimStart('﻿')), settings)) doc = XDocument.Load(r);
            }
            catch (XmlException ex) { throw new FormatException("solution.xml is not valid XML: " + ex.Message); }
            var m = Find(doc.Root, "SolutionManifest");
            if (m == null) throw new FormatException("solution.xml has no SolutionManifest element.");
            var info = new SolutionManifestInfo
            {
                UniqueName = Text(m, "UniqueName"),
                Version = Text(m, "Version"),
                FriendlyName = LocalizedName(m)
            };
            var managed = Text(m, "Managed");
            info.Managed = managed == "1" || string.Equals(managed, "true", StringComparison.OrdinalIgnoreCase);
            var pub = Find(m, "Publisher");
            if (pub != null)
            {
                info.PublisherUniqueName = Text(pub, "UniqueName");
                info.PublisherFriendlyName = LocalizedName(pub);
            }
            if (string.IsNullOrEmpty(info.UniqueName)) throw new FormatException("solution.xml has no UniqueName.");
            return info;
        }

        private static XElement Find(XElement parent, string name)
        {
            if (parent == null) return null;
            if (parent.Name.LocalName == name) return parent;
            foreach (var e in parent.Elements()) if (e.Name.LocalName == name) return e;
            return null;
        }

        private static string Text(XElement parent, string name)
        {
            foreach (var e in parent.Elements()) if (e.Name.LocalName == name) return e.Value.Trim();
            return null;
        }

        private static string LocalizedName(XElement parent)
        {
            foreach (var names in parent.Elements())
            {
                if (names.Name.LocalName != "LocalizedNames") continue;
                foreach (var n in names.Elements())
                {
                    var d = n.Attribute("description");
                    if (d != null && !string.IsNullOrEmpty(d.Value)) return d.Value;
                }
            }
            return null;
        }

        /// <summary>Compares dotted versions numerically. Returns null when either is unparseable.</summary>
        public static int? CompareVersions(string a, string b)
        {
            Version va, vb;
            if (!TryVer(a, out va) || !TryVer(b, out vb)) return null;
            return Math.Sign(va.CompareTo(vb));
        }

        private static bool TryVer(string s, out Version v)
        {
            v = null;
            if (string.IsNullOrWhiteSpace(s)) return false;
            var parts = s.Trim().Split('.');
            if (parts.Length > 4) return false;
            var n = new int[4];
            for (var i = 0; i < parts.Length; i++)
                if (!int.TryParse(parts[i], out n[i]) || n[i] < 0) return false;
            v = new Version(n[0], n[1], n[2], n[3]);
            return true;
        }
    }
}
