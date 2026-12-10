using System;
using System.Collections.Generic;

namespace DataverseMcpMultiplexer.Guardrails
{
    public static class WriteClassifier
    {
        // Explicit allowlist of SDK messages known to be read-only (besides the Retrieve* family).
        private static readonly HashSet<string> ReadMessages = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "WhoAmI",
            "FetchXmlToQueryExpression",
            "QueryExpressionToFetchXml",
            "ConvertFetchXmlToQueryExpression",
            "ConvertQueryExpressionToFetchXml",
            "GetAllTimeZonesWithDisplayName",
            "GetTimeZoneCodeByLocalizedName",
            "IsBackOfficeInstalled",
            "CalculateTotalTimeIncident",
            "CheckIncomingEmail",
            "GetValidManyToMany",
            "GetValidReferencedEntities",
            "GetValidReferencingEntities",
            "GetDefaultPriceLevel",
            "GetQuantityDecimal",
            "ValidateSavedQuery",
            "RetrieveVersion",
            "DownloadReportDefinition"
            // ExportSolution / ExportTranslation are refused outright by execute_request (see WriteSafety.IsFileExportMessage).
        };

        /// <summary>True only for messages on the known-read allowlist or in the Retrieve* family.</summary>
        public static bool IsReadMessage(string requestName)
        {
            var n = Normalize(requestName);
            if (n.Length == 0) return false;
            // Custom APIs carry a publisher prefix with an underscore (e.g. new_RetrieveFoo); only plain SDK names may be read-classified.
            for (var i = 0; i < n.Length; i++) if (!char.IsLetterOrDigit(n[i])) return false;
            if (ReadMessages.Contains(n)) return true;
            return n.StartsWith("Retrieve", StringComparison.OrdinalIgnoreCase);
        }

        public static string Normalize(string requestName)
        {
            if (string.IsNullOrWhiteSpace(requestName)) return string.Empty;
            var n = requestName.Trim();
            var dot = n.LastIndexOf('.');
            if (dot >= 0) n = n.Substring(dot + 1);
            if (n.EndsWith("Request", StringComparison.OrdinalIgnoreCase) && n.Length > "Request".Length)
                n = n.Substring(0, n.Length - "Request".Length);
            return n;
        }

        public static bool IsReadHttpMethod(string method)
        {
            if (string.IsNullOrEmpty(method)) return false;
            var m = method.Trim().ToUpperInvariant();
            return m == "GET" || m == "HEAD";
        }
    }
}
