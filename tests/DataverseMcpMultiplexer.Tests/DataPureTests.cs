using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using DataverseMcpMultiplexer.Tools.Pure;
using Xunit;

namespace DataverseMcpMultiplexer.Tests
{
    public class CsvParserTests
    {
        [Fact]
        public void ParsesSimpleWithBomAndTrailingNewline()
        {
            var r = CsvParser.Parse("﻿a,b\r\n1,2\r\n");
            Assert.Equal(2, r.Count);
            Assert.Equal(new[] { "a", "b" }, r[0]);
            Assert.Equal(new[] { "1", "2" }, r[1]);
        }

        [Fact]
        public void HandlesQuotesCommasNewlinesAndEscapedQuotes()
        {
            var r = CsvParser.Parse("n,d\n\"Smith, J\",\"say \"\"hi\"\"\nthere\"\nx,y");
            Assert.Equal(3, r.Count);
            Assert.Equal("Smith, J", r[1][0]);
            Assert.Equal("say \"hi\"\nthere", r[1][1]);
            Assert.Equal("y", r[2][1]);
        }

        [Fact]
        public void KeepsEmptyCellsAndSkipsBlankLines()
        {
            var r = CsvParser.Parse("a,b,c\n\n1,,3\n,,\n");
            Assert.Equal(3, r.Count);
            Assert.Equal(new[] { "1", "", "3" }, r[1]);
            Assert.Equal(new[] { "", "", "" }, r[2]);
        }

        [Fact]
        public void QuotedEmptyLineIsARow()
        {
            var r = CsvParser.Parse("a\n\"\"\n");
            Assert.Equal(2, r.Count);
            Assert.Equal("", r[1][0]);
        }

        [Fact]
        public void UnterminatedQuoteThrows()
        {
            Assert.Throws<FormatException>(() => CsvParser.Parse("a\n\"open"));
        }

        [Fact]
        public void TableTrimsHeadersPadsShortRowsRejectsLong()
        {
            var t = CsvParser.ParseTable(" a , b \n1\n");
            Assert.Equal(new[] { "a", "b" }, t.Headers);
            Assert.Equal(new[] { "1", "" }, t.Rows[0]);
            Assert.Throws<FormatException>(() => CsvParser.ParseTable("a\n1,2"));
            Assert.Throws<FormatException>(() => CsvParser.ParseTable(""));
        }

        [Fact]
        public void LastLineWithoutNewlineAndLoneCr()
        {
            var r = CsvParser.Parse("a\rb");
            Assert.Equal(2, r.Count);
        }
    }

    public class DuplicateGrouperTests
    {
        private static IDictionary<string, string> R(string k) { return new Dictionary<string, string> { ["email"] = k }; }

        [Fact]
        public void GroupsCaseInsensitivelyAndFiltersSingletonsAndEmpties()
        {
            var g = DuplicateGrouper.GroupRows(new[] { R("A@x.com"), R("a@x.com"), R("b@x.com"), R(""), R(null), R(" ") }, new[] { "email" }, true);
            Assert.Single(g);
            Assert.Equal(2, g[0].Count);
            Assert.Equal("A@x.com", g[0].Values["email"]);
        }

        [Fact]
        public void CaseSensitiveKeepsThemApart()
        {
            var g = DuplicateGrouper.GroupRows(new[] { R("A"), R("a") }, new[] { "email" }, false);
            Assert.Empty(g);
        }

        [Fact]
        public void FromCountsOrdersByCountDescMergesAndDropsSingles()
        {
            var rows = new List<Tuple<IDictionary<string, string>, long>>
            {
                Tuple.Create(R("x"), 2L), Tuple.Create(R("y"), 5L), Tuple.Create(R("z"), 1L), Tuple.Create(R("X"), 1L), Tuple.Create(R(null), 9L)
            };
            var g = DuplicateGrouper.FromCounts(rows, new[] { "email" }, true);
            Assert.Equal(new[] { "y", "x" }, g.Select(x => x.Values["email"]));
            Assert.Equal(3, g[1].Count);
            Assert.Equal(6, DuplicateGrouper.SurplusRecords(g));
        }

        [Fact]
        public void MultiColumnKeysDoNotCollide()
        {
            var rows = new List<IDictionary<string, string>>
            {
                new Dictionary<string,string>{["a"]="ab",["b"]="c"},
                new Dictionary<string,string>{["a"]="a",["b"]="bc"}
            };
            Assert.Empty(DuplicateGrouper.GroupRows(rows, new[] { "a", "b" }, true));
        }

        [Fact]
        public void ValueToStringNormalises()
        {
            Assert.Equal("abc", DuplicateGrouper.ValueToString(new JObject { ["entity"] = "c", ["id"] = "ABC" }));
            Assert.Equal("1", DuplicateGrouper.ValueToString(new JValue(true)));
            Assert.Equal("5", DuplicateGrouper.ValueToString(new JValue(5)));
            Assert.Null(DuplicateGrouper.ValueToString(JValue.CreateNull()));
            Assert.Equal("x", DuplicateGrouper.ValueToString(new JValue("x")));
        }
    }

    public class WriteSafetyTests
    {
        [Theory]
        [InlineData("accounts?$top=3", true)]
        [InlineData("accounts(11111111-1111-1111-1111-111111111111)?$select=name", true)]
        [InlineData("../x", false)]
        [InlineData("a/%2e%2e/b", false)]
        [InlineData("a/%252e%252e/b", false)]
        [InlineData("a/.%2e/b", false)]
        [InlineData("a%5cb", false)]
        [InlineData("a\\b", false)]
        [InlineData("a%0d%0ab", false)]
        [InlineData("https://evil/x", false)]
        [InlineData("a%3a%2f%2fb", false)]
        [InlineData("", false)]
        [InlineData("accounts?$filter=name eq 'a..b'", true)]
        public void WebApiPathSafety(string path, bool safe)
        {
            Assert.Equal(safe, WriteSafety.IsSafeWebApiPath(path));
        }

        [Theory]
        [InlineData("X-HTTP-Method-Override", true)]
        [InlineData("x-http-method", true)]
        [InlineData("X-Method-Override", true)]
        [InlineData("Prefer", false)]
        [InlineData("If-Match", false)]
        public void MethodOverrideHeaders(string h, bool blocked)
        {
            Assert.Equal(blocked, WriteSafety.IsMethodOverrideHeader(h));
        }

        [Theory]
        [InlineData("RetrieveMultiple", true)]
        [InlineData("retrieve_DoWrite", false)]
        [InlineData("Retrieve DoWrite", false)]
        [InlineData("Retrieve\u200b", false)]
        [InlineData("", false)]
        public void PlainMessageNames(string n, bool plain)
        {
            Assert.Equal(plain, WriteSafety.IsPlainMessageName(n));
        }
    }

    public class CsvMoreTests
    {
        [Fact]
        public void WhitespaceOnlyLinesAreSkipped()
        {
            var r = CsvParser.Parse("a,b\n1,2\n   \n\t\n");
            Assert.Equal(2, r.Count);
        }

        [Fact]
        public void HeaderOnlyGivesNoRows()
        {
            var t = CsvParser.ParseTable("a,b\r\n");
            Assert.Empty(t.Rows);
        }

        [Fact]
        public void CrlfInsideQuotesIsPreserved()
        {
            var r = CsvParser.Parse("a\r\n\"x\r\ny\"\r\n");
            Assert.Equal("x\r\ny", r[1][0]);
        }

        [Fact]
        public void TrailingCommaMakesAnEmptyLastCell()
        {
            var r = CsvParser.Parse("a,b\n1,\n");
            Assert.Equal(new[] { "1", "" }, r[1]);
        }
    }

    public class DuplicateGrouperMoreTests
    {
        [Fact]
        public void ValueToStringDecimalsAndNestedValue()
        {
            Assert.Equal("1.5", DuplicateGrouper.ValueToString(new JValue(1.5m)));
            Assert.Equal(DuplicateGrouper.ValueToString(new JValue(2.0)), DuplicateGrouper.ValueToString(new JValue(2)));
            Assert.Equal("7", DuplicateGrouper.ValueToString(new JObject { ["value"] = 7 }));
        }

        [Fact]
        public void GroupRowsIgnoresRowsMissingAKey()
        {
            var rows = new List<IDictionary<string, string>>
            {
                new Dictionary<string,string>{["a"]="x"}, new Dictionary<string,string>{["a"]="x"}
            };
            Assert.Empty(DuplicateGrouper.GroupRows(rows, new[] { "a", "b" }, true));
        }
    }
}
