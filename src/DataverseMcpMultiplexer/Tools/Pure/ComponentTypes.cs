using System;
using System.Collections.Generic;

namespace DataverseMcpMultiplexer.Tools.Pure
{
    /// <summary>
    /// Dataverse solution component type numbers. Source: Microsoft Learn, solutioncomponent table, 'componenttype' global option set
    /// (https://learn.microsoft.com/power-apps/developer/data-platform/reference/entities/solutioncomponent).
    /// </summary>
    public static class ComponentTypes
    {
        private static readonly Dictionary<int, string> Map = new Dictionary<int, string>
        {
            { 1, "Entity" }, { 2, "Attribute" }, { 3, "Relationship" }, { 4, "Attribute Picklist Value" }, { 5, "Attribute Lookup Value" },
            { 6, "View Attribute" }, { 7, "Localized Label" }, { 8, "Relationship Extra Condition" }, { 9, "Option Set" },
            { 10, "Entity Relationship" }, { 11, "Entity Relationship Role" }, { 12, "Entity Relationship Relationships" },
            { 13, "Managed Property" }, { 14, "Entity Key" }, { 16, "Privilege" }, { 17, "PrivilegeObjectTypeCode" }, { 18, "Index" },
            { 20, "Role" }, { 21, "Role Privilege" }, { 22, "Display String" }, { 23, "Display String Map" }, { 24, "Form" },
            { 25, "Organization" }, { 26, "Saved Query" }, { 29, "Workflow" }, { 31, "Report" }, { 32, "Report Entity" },
            { 33, "Report Category" }, { 34, "Report Visibility" }, { 35, "Attachment" }, { 36, "Email Template" },
            { 37, "Contract Template" }, { 38, "KB Article Template" }, { 39, "Mail Merge Template" }, { 44, "Duplicate Rule" },
            { 45, "Duplicate Rule Condition" }, { 46, "Entity Map" }, { 47, "Attribute Map" }, { 48, "Ribbon Command" },
            { 49, "Ribbon Context Group" }, { 50, "Ribbon Customization" }, { 52, "Ribbon Rule" }, { 53, "Ribbon Tab To Command Map" },
            { 55, "Ribbon Diff" }, { 59, "Saved Query Visualization" }, { 60, "System Form" }, { 61, "Web Resource" }, { 62, "Site Map" },
            { 63, "Connection Role" }, { 64, "Complex Control" }, { 65, "Hierarchy Rule" }, { 66, "Custom Control" },
            { 68, "Custom Control Default Config" }, { 70, "Field Security Profile" }, { 71, "Field Permission" },
            { 90, "Plugin Type" }, { 91, "Plugin Assembly" }, { 92, "SDK Message Processing Step" }, { 93, "SDK Message Processing Step Image" },
            { 95, "Service Endpoint" }, { 150, "Routing Rule" }, { 151, "Routing Rule Item" }, { 152, "SLA" }, { 153, "SLA Item" },
            { 154, "Convert Rule" }, { 155, "Convert Rule Item" }, { 161, "Mobile Offline Profile" }, { 162, "Mobile Offline Profile Item" },
            { 165, "Similarity Rule" }, { 166, "Data Source Mapping" }, { 201, "SDKMessage" }, { 202, "SDKMessageFilter" },
            { 203, "SdkMessagePair" }, { 204, "SdkMessageRequest" }, { 205, "SdkMessageRequestField" }, { 206, "SdkMessageResponse" },
            { 207, "SdkMessageResponseField" }, { 208, "Import Map" }, { 210, "WebWizard" }, { 300, "Canvas App" },
            { 371, "Connector" }, { 372, "Connector" }, { 380, "Environment Variable Definition" }, { 381, "Environment Variable Value" },
            { 400, "AI Project Type" }, { 401, "AI Project" }, { 402, "AI Configuration" }, { 430, "Entity Analytics Configuration" },
            { 431, "Attribute Image Configuration" }, { 432, "Entity Image Configuration" }
        };

        public static string Label(int type)
        {
            string s;
            return Map.TryGetValue(type, out s) ? s : "Unknown(" + type + ")";
        }

        public static bool IsKnown(int type) { return Map.ContainsKey(type); }

        /// <summary>Accepts an integer or a label (case-insensitive, spaces/underscores ignored, e.g. 'savedquery', 'Saved Query', 'webresource').</summary>
        public static bool TryParse(string s, out int type)
        {
            type = 0;
            if (string.IsNullOrWhiteSpace(s)) return false;
            if (int.TryParse(s.Trim(), out type)) return true;
            var key = Norm(s);
            if (key == "view" || key == "savedview") key = "savedquery";
            if (key == "chart") key = "savedqueryvisualization";
            if (key == "table") key = "entity";
            if (key == "column" || key == "field") key = "attribute";
            if (key == "pluginstep" || key == "step") key = "sdkmessageprocessingstep";
            // Model-driven forms are System Form (60); type 24 "Form" is a legacy component that dependency calls rarely use.
            if (key == "form" || key == "mainform" || key == "quickform" || key == "quickcreateform" || key == "card" || key == "cardform") key = "systemform";
            foreach (var kv in Map)
                if (Norm(kv.Value) == key) { type = kv.Key; return true; }
            return false;
        }

        private static string Norm(string s)
        {
            var sb = new System.Text.StringBuilder();
            foreach (var c in s) if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
            return sb.ToString();
        }

        /// <summary>Workflow.category option set: Learn 'workflow' table.</summary>
        public static string WorkflowCategory(int c)
        {
            switch (c)
            {
                case 0: return "Workflow";
                case 1: return "Dialog";
                case 2: return "Business Rule";
                case 3: return "Action";
                case 4: return "Business Process Flow";
                case 5: return "Modern Flow";
                case 6: return "Desktop Flow";
                case 7: return "AI Flow";
                default: return "Category(" + c + ")";
            }
        }

        /// <summary>dependency.dependencytype: 0 None, 1 Solution Internal, 2 Published, 4 Unpublished.</summary>
        public static string DependencyType(int t)
        {
            switch (t)
            {
                case 0: return "None";
                case 1: return "SolutionInternal";
                case 2: return "Published";
                case 4: return "Unpublished";
                default: return "Type(" + t + ")";
            }
        }
    }
}
