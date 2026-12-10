using System.Linq;
using DataverseMcpMultiplexer.Tools.Pure;
using Xunit;

namespace DataverseMcpMultiplexer.Tests
{
    public class SolutionPureTests
    {
        [Fact]
        public void ComponentTypeLabels()
        {
            Assert.Equal("Entity", ComponentTypes.Label(1));
            Assert.Equal("System Form", ComponentTypes.Label(60));
            Assert.Equal("Unknown(9999)", ComponentTypes.Label(9999));
            Assert.Equal("Business Rule", ComponentTypes.WorkflowCategory(2));
            Assert.Equal("Published", ComponentTypes.DependencyType(2));
        }

        [Theory]
        [InlineData("26", 26)]
        [InlineData("savedquery", 26)]
        [InlineData("Saved Query", 26)]
        [InlineData("view", 26)]
        [InlineData("web_resource", 61)]
        [InlineData("SystemForm", 60)]
        public void ComponentTypeParse(string s, int expected)
        {
            int t;
            Assert.True(ComponentTypes.TryParse(s, out t));
            Assert.Equal(expected, t);
        }

        [Fact]
        public void ComponentTypeParseRejectsUnknown()
        {
            int t;
            Assert.False(ComponentTypes.TryParse("nonsense", out t));
        }

        [Fact]
        public void WholeWordMatching()
        {
            var re = TextScan.WordRegex("new_code");
            Assert.Equal(2, TextScan.CountMatches(re, "<attribute name=\"new_code\"/> and NEW_CODE."));
            Assert.Equal(0, TextScan.CountMatches(re, "new_codex xnew_code new_code2 my_new_code"));
            Assert.Equal(1, TextScan.CountMatches(re, "a.new_code=1"));
        }

        [Fact]
        public void SnippetIsShortAndCentred()
        {
            var re = TextScan.WordRegex("abc");
            var text = new string('x', 300) + " abc " + new string('y', 300);
            var s = TextScan.Snippet(re, text, 120);
            Assert.True(s.Length <= 126);
            Assert.Contains("abc", s);
            Assert.StartsWith("...", s);
            Assert.Null(TextScan.Snippet(re, "nothing", 120));
            Assert.Equal("a b abc", TextScan.Snippet(re, "a\n b   abc", 120));
        }

        [Fact]
        public void CsvContains()
        {
            Assert.True(TextScan.CsvContains("name, Telephone1,emailaddress1", "telephone1"));
            Assert.False(TextScan.CsvContains("telephone10", "telephone1"));
            Assert.False(TextScan.CsvContains(null, "x"));
        }

        [Fact]
        public void PublishXmlEscapes()
        {
            var xml = TextScan.PublishEntitiesXml(new[] { "account", "a&b<c" });
            Assert.Equal("<importexportxml><entities><entity>account</entity><entity>a&amp;b&lt;c</entity></entities></importexportxml>", xml);
        }

        private const string SolXml = "<?xml version=\"1.0\" encoding=\"utf-8\"?><ImportExportXml version=\"9.2\" SolutionPackageVersion=\"9.2\">" +
            "<SolutionManifest><UniqueName>MySol</UniqueName><LocalizedNames><LocalizedName description=\"My Solution\" languagecode=\"1033\" /></LocalizedNames>" +
            "<Version>1.2.0.5</Version><Managed>1</Managed><Publisher><UniqueName>contoso</UniqueName>" +
            "<LocalizedNames><LocalizedName description=\"Contoso Ltd\" languagecode=\"1033\" /></LocalizedNames></Publisher></SolutionManifest></ImportExportXml>";

        [Fact]
        public void ParsesSolutionXml()
        {
            var i = SolutionXml.Parse("﻿" + SolXml);
            Assert.Equal("MySol", i.UniqueName);
            Assert.Equal("1.2.0.5", i.Version);
            Assert.True(i.Managed);
            Assert.Equal("My Solution", i.FriendlyName);
            Assert.Equal("contoso", i.PublisherUniqueName);
            Assert.Equal("Contoso Ltd", i.PublisherFriendlyName);
        }

        [Fact]
        public void SolutionXmlErrors()
        {
            Assert.Throws<System.FormatException>(() => SolutionXml.Parse("<a/>"));
            Assert.Throws<System.FormatException>(() => SolutionXml.Parse("not xml"));
        }

        [Fact]
        public void VersionComparison()
        {
            Assert.Equal(-1, SolutionXml.CompareVersions("1.0.0.9", "1.0.0.10"));
            Assert.Equal(0, SolutionXml.CompareVersions("1.0", "1.0.0.0"));
            Assert.Equal(1, SolutionXml.CompareVersions("2.0.0.0", "1.9.9.9"));
            Assert.Null(SolutionXml.CompareVersions("abc", "1.0"));
        }

        [Fact]
        public void ParsesImportJob()
        {
            var xml = "<importexportxml start=\"1\" stop=\"2\" result=\"failure\">" +
                "<solutionManifests><solutionManifest><UniqueName>S</UniqueName><result result=\"success\" errorcode=\"0\" errortext=\"\"/></solutionManifest></solutionManifests>" +
                "<entities><entity name=\"account\"><result result=\"success\" errorcode=\"0\" errortext=\"\"/>" +
                "<entityattributes><entityattribute name=\"foo\"><result result=\"failure\" errorcode=\"0x80048408\" errortext=\"Bad thing\"/></entityattribute></entityattributes></entity></entities>" +
                "<Workflows><Workflow name=\"wf1\"><result result=\"warning\" errorcode=\"1\" errortext=\"careful\"/></Workflow></Workflows></importexportxml>";
            var s = ImportJobXml.Parse(xml, 100);
            Assert.Equal("failure", s.OverallResult);
            Assert.Equal(4, s.Total);
            Assert.Equal(2, s.Succeeded);
            Assert.Equal(1, s.Failed);
            Assert.Equal(1, s.Warnings);
            Assert.Equal(2, s.Problems.Count);
            var f = s.Problems.First(p => p.Result == "failure");
            Assert.Equal("entityattribute", f.Type);
            Assert.Equal("foo", f.Name);
            Assert.Equal("0x80048408", f.ErrorCode);
            Assert.Equal("Bad thing", f.ErrorText);
        }

        [Fact]
        public void ImportJobCapsAndHandlesBadInput()
        {
            var many = "<r>" + string.Concat(Enumerable.Range(0, 10).Select(i => "<c name=\"n" + i + "\"><result result=\"failure\"/></c>")) + "</r>";
            var s = ImportJobXml.Parse(many, 3);
            Assert.Equal(3, s.Problems.Count);
            Assert.Equal(10, s.Failed);
            Assert.Equal("failure", s.OverallResult);
            Assert.Equal("unparseable", ImportJobXml.Parse("<<", 5).OverallResult);
            Assert.Null(ImportJobXml.Parse("", 5).OverallResult);
        }

        [Fact]
        public void ComponentTypeMapMatchesLearn()
        {
            Assert.Equal("Canvas App", ComponentTypes.Label(300));
            Assert.Equal("Environment Variable Definition", ComponentTypes.Label(380));
            Assert.Equal("SDK Message Processing Step Image", ComponentTypes.Label(93));
            Assert.Equal("Web Resource", ComponentTypes.Label(61));
            Assert.Equal("Modern Flow", ComponentTypes.WorkflowCategory(5));
            Assert.Equal("Unpublished", ComponentTypes.DependencyType(4));
            Assert.True(ComponentTypes.IsKnown(29));
            Assert.False(ComponentTypes.IsKnown(15));
        }

        [Theory]
        [InlineData("table", 1)]
        [InlineData("column", 2)]
        [InlineData("pluginstep", 92)]
        [InlineData("  Workflow ", 29)]
        [InlineData("chart", 59)]
        public void ComponentTypeAliases(string s, int expected)
        {
            int t;
            Assert.True(ComponentTypes.TryParse(s, out t));
            Assert.Equal(expected, t);
            int u;
            Assert.False(ComponentTypes.TryParse("", out u));
            Assert.False(ComponentTypes.TryParse(null, out u));
        }

        [Fact]
        public void WordRegexEscapesAndAnchors()
        {
            var re = TextScan.WordRegex("a.b");
            Assert.Equal(0, TextScan.CountMatches(re, "axb"));
            Assert.Equal(1, TextScan.CountMatches(re, "(a.b)"));
            Assert.Equal(1, TextScan.CountMatches(TextScan.WordRegex("x"), "x"));
            Assert.Equal(0, TextScan.CountMatches(TextScan.WordRegex("x"), null));
            // hyphen and quote count as boundaries (FetchXML attribute="x", JS "x")
            Assert.Equal(2, TextScan.CountMatches(TextScan.WordRegex("statecode"), "attribute=\"statecode\" getAttribute('statecode')"));
        }

        [Fact]
        public void SnippetAtStartAndEnd()
        {
            var re = TextScan.WordRegex("abc");
            var head = TextScan.Snippet(re, "abc def" + new string('z', 500), 10);
            Assert.False(head.StartsWith("..."));
            Assert.EndsWith("...", head);
            var s = TextScan.Snippet(re, new string('q', 500) + " abc", 20);
            Assert.StartsWith("...", s);
            Assert.False(s.EndsWith("..."));
            Assert.True(s.Length <= 23);
        }

        [Fact]
        public void SolutionXmlVariants()
        {
            var i = SolutionXml.Parse("<ImportExportXml><SolutionManifest><UniqueName>U</UniqueName><Version>1.0</Version><Managed>0</Managed></SolutionManifest></ImportExportXml>");
            Assert.False(i.Managed);
            Assert.Null(i.PublisherUniqueName);
            Assert.Null(i.FriendlyName);
            Assert.Throws<System.FormatException>(() => SolutionXml.Parse("<ImportExportXml><SolutionManifest><Version>1.0</Version></SolutionManifest></ImportExportXml>"));
            // DTD / XXE is refused
            Assert.Throws<System.FormatException>(() => SolutionXml.Parse("<!DOCTYPE a [<!ENTITY x SYSTEM \"file:///etc/passwd\">]><ImportExportXml><SolutionManifest><UniqueName>&x;</UniqueName></SolutionManifest></ImportExportXml>"));
        }

        [Fact]
        public void VersionEdgeCases()
        {
            Assert.Null(SolutionXml.CompareVersions("1.2.3.4.5", "1.0"));
            Assert.Null(SolutionXml.CompareVersions("-1.0", "1.0"));
            Assert.Null(SolutionXml.CompareVersions(null, "1.0"));
            Assert.Equal(1, SolutionXml.CompareVersions("1.10", "1.9"));
            Assert.Null(SolutionXml.CompareVersions("99999999999.0", "1.0"));
        }

        [Fact]
        public void ImportJobSuccessWithoutRootResult()
        {
            var s = ImportJobXml.Parse("<importexportxml><entities><entity><result result=\"success\"/></entity></entities></importexportxml>", 10);
            Assert.Equal("success", s.OverallResult);
            Assert.Empty(s.Problems);
            var w = ImportJobXml.Parse("<importexportxml><a name=\"n\"><RESULT Result=\"Warning\" ErrorText=\"t\"/></a></importexportxml>", 10);
            Assert.Equal("warning", w.OverallResult);
            Assert.Equal("n", w.Problems[0].Name);
            Assert.Equal("t", w.Problems[0].ErrorText);
            Assert.Equal("unknown", ImportJobXml.Parse("<importexportxml/>", 10).OverallResult);
            Assert.Equal("unparseable", ImportJobXml.Parse("<!DOCTYPE a [<!ENTITY x \"y\">]><a/>", 10).OverallResult);
        }
    }
}
