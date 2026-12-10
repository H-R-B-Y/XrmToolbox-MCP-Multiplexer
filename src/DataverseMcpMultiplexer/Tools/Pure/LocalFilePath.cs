using System;
using System.Collections.Generic;

namespace DataverseMcpMultiplexer.Tools.Pure
{
    /// <summary>Text-only checks for file paths supplied by an MCP client. Never touches the file system.</summary>
    public static class LocalFilePath
    {
        private static readonly HashSet<string> ReservedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
        };

        /// <summary>
        /// True only for an exact, already-canonical local Windows file path such as <c>C:\Exports\Sol.zip</c>:
        /// drive letter + backslashes, no relative segments, no UNC/device prefixes (\\server, \\?\, \\.\), no forward slashes,
        /// no wildcards, no alternate data streams, no trailing dots/spaces that Windows would silently strip, no reserved device names.
        /// The path the caller gives is then exactly the path that is opened.
        /// </summary>
        public static bool IsExactLocalPath(string path)
        {
            if (string.IsNullOrEmpty(path) || path.Length < 4 || path.Length > 32767) return false;
            if (path.Trim() != path) return false;
            var drive = path[0];
            if (!((drive >= 'A' && drive <= 'Z') || (drive >= 'a' && drive <= 'z')) || path[1] != ':' || path[2] != '\\') return false;

            for (var i = 0; i < path.Length; i++)
            {
                var c = path[i];
                if (c < 0x20 || c == 0x7f) return false;
                if (c == '/' || c == '*' || c == '?' || c == '"' || c == '<' || c == '>' || c == '|') return false;
                if (c == ':' && i != 1) return false; // alternate data streams (file.zip:stream)
            }

            var segments = path.Substring(3).Split('\\');
            foreach (var seg in segments)
            {
                if (seg.Length == 0) return false;                         // "C:\a\\b" or trailing "\"
                if (seg == "." || seg == "..") return false;
                if (seg.EndsWith(".") || seg.EndsWith(" ")) return false;  // Windows strips these, so the opened path would differ
                var dot = seg.IndexOf('.');
                var stem = dot < 0 ? seg : seg.Substring(0, dot);
                if (ReservedNames.Contains(stem.TrimEnd())) return false;
            }
            return true;
        }
    }
}
