using System;
using System.Collections.Generic;
using System.Text;

namespace DataverseMcpMultiplexer.Tools.Pure
{
    /// <summary>Header row plus data rows of a parsed CSV document.</summary>
    public sealed class CsvTable
    {
        public List<string> Headers = new List<string>();
        public List<List<string>> Rows = new List<List<string>>();
    }

    /// <summary>RFC-4180-ish CSV parser: quoted cells, doubled quotes, commas/newlines inside quotes, CRLF/LF/CR, BOM, trailing newline. Blank lines are skipped.</summary>
    public static class CsvParser
    {
        public static List<List<string>> Parse(string text)
        {
            var rows = new List<List<string>>();
            if (string.IsNullOrEmpty(text)) return rows;
            if (text[0] == '﻿') text = text.Substring(1);

            var row = new List<string>();
            var cell = new StringBuilder();
            var inQuotes = false;
            var cellQuoted = false;
            var line = 1;
            var quoteLine = 0;
            var wasQuoted = false;

            Action endCell = () => { row.Add(cell.ToString()); cell.Clear(); cellQuoted = false; };
            Action endRow = () =>
            {
                endCell();
                // a blank (or whitespace-only) line yields a single unquoted empty cell: skip it
                if (!(row.Count == 1 && row[0].Trim().Length == 0 && !wasQuoted)) rows.Add(row);
                row = new List<string>();
                wasQuoted = false;
            };

            for (var i = 0; i < text.Length; i++)
            {
                var c = text[i];
                if (inQuotes)
                {
                    if (c == '"')
                    {
                        if (i + 1 < text.Length && text[i + 1] == '"') { cell.Append('"'); i++; }
                        else inQuotes = false;
                    }
                    else
                    {
                        if (c == '\n') line++;
                        cell.Append(c);
                    }
                    continue;
                }
                if (c == '"' && cell.Length == 0 && !cellQuoted)
                {
                    inQuotes = true; cellQuoted = true; wasQuoted = true; quoteLine = line;
                }
                else if (c == ',') endCell();
                else if (c == '\r' || c == '\n')
                {
                    if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                    line++;
                    endRow();
                }
                else cell.Append(c);
            }
            if (inQuotes) throw new FormatException("Unterminated quoted cell starting on line " + quoteLine + ".");
            if (cell.Length > 0 || cellQuoted || row.Count > 0) endRow();
            return rows;
        }

        /// <summary>Parses text whose first row is a header. Header names are trimmed; rows longer than the header throw, shorter rows are padded with empty cells.</summary>
        public static CsvTable ParseTable(string text)
        {
            var all = Parse(text);
            if (all.Count == 0) throw new FormatException("CSV is empty: a header row of attribute logical names is required.");
            var t = new CsvTable();
            foreach (var h in all[0]) t.Headers.Add((h ?? "").Trim());
            for (var r = 1; r < all.Count; r++)
            {
                var cells = all[r];
                if (cells.Count > t.Headers.Count)
                    throw new FormatException("Data row " + r + " has " + cells.Count + " cells but the header has " + t.Headers.Count + ".");
                while (cells.Count < t.Headers.Count) cells.Add("");
                t.Rows.Add(cells);
            }
            return t;
        }
    }
}
