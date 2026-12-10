using Newtonsoft.Json.Linq;
using DataverseMcpMultiplexer.Guardrails;
using DataverseMcpMultiplexer.Tools.Pure;
using Xunit;

namespace DataverseMcpMultiplexer.Tests
{
    public class FileExportBlockTests
    {
        [Theory]
        [InlineData("ExportSolution", true)]
        [InlineData("ExportSolutionRequest", true)]
        [InlineData("Microsoft.Crm.Sdk.Messages.ExportSolutionRequest", true)]
        [InlineData("exportcompressedsolution", true)]
        [InlineData("ExportSolutionAsync", true)]
        [InlineData("DownloadSolutionExportData", true)]
        [InlineData("ExportTranslationRequest", true)]
        [InlineData("RetrieveVersion", false)]
        [InlineData("ImportSolution", false)]
        [InlineData("", false)]
        [InlineData(null, false)]
        public void Sdk_messages(string name, bool expected)
        {
            Assert.Equal(expected, WriteSafety.IsFileExportMessage(name));
        }

        [Theory]
        [InlineData("ExportSolution", null, true)]
        [InlineData("/api/data/v9.2/ExportSolution", null, true)]
        [InlineData("Microsoft.Dynamics.CRM.ExportSolution", null, true)]
        [InlineData("Export%53olution", null, true)]
        [InlineData("ExportTranslation()", null, true)]
        [InlineData("$batch", "POST /api/data/v9.2/ExportSolution HTTP/1.1", true)]
        [InlineData("$batch", "PATCH accounts(1)", false)]
        [InlineData("solutions?$filter=contains(uniquename,'ExportSolution')", null, false)]
        [InlineData("accounts?$top=5", null, false)]
        [InlineData("WhoAmI", null, false)]
        public void Web_api_paths(string path, string body, bool expected)
        {
            Assert.Equal(expected, WriteSafety.IsFileExportWebApiCall(path, body));
        }
    }

    public class LocalFilePathTests
    {
        [Theory]
        [InlineData(@"C:\Exports\Sol_1_0_0_0.zip", true)]
        [InlineData(@"d:\a b\sol.zip", true)]
        [InlineData(@"C:\Users\me\AppData\Local\DataverseMcpMultiplexer\Exports\Dev_Sol_20260101-120000.zip", true)]
        [InlineData(@"C:\Exports\..\Windows\sol.zip", false)]
        [InlineData(@"C:\Exports\.\sol.zip", false)]
        [InlineData(@"C:/Exports/sol.zip", false)]
        [InlineData(@"C:Exports\sol.zip", false)]
        [InlineData(@"Exports\sol.zip", false)]
        [InlineData(@"\\server\share\sol.zip", false)]
        [InlineData(@"\\?\C:\sol.zip", false)]
        [InlineData(@"\\.\C:\sol.zip", false)]
        [InlineData(@"C:\Exports\*.zip", false)]
        [InlineData(@"C:\Exports\sol.zip:hidden", false)]
        [InlineData(@"C:\Exports\\sol.zip", false)]
        [InlineData(@"C:\Exports\sol.zip ", false)]
        [InlineData(@" C:\Exports\sol.zip", false)]
        [InlineData(@"C:\Exports.\sol.zip", false)]
        [InlineData(@"C:\NUL.zip", false)]
        [InlineData(@"C:\Exports\com1.zip", false)]
        [InlineData(@"C:\Exports\", false)]
        [InlineData("", false)]
        [InlineData(null, false)]
        public void Exact_path(string path, bool expected)
        {
            Assert.Equal(expected, LocalFilePath.IsExactLocalPath(path));
        }
    }

    public class RedactorKeyTests
    {
        [Theory]
        [InlineData("password", true)]
        [InlineData("new_password", true)]
        [InlineData("Client_Secret", true)]
        [InlineData("clientSecret", true)]
        [InlineData("refresh_token", true)]
        [InlineData("accessToken", true)]
        [InlineData("Authorization", true)]
        [InlineData("x-api-key", true)]
        [InlineData("token", true)]
        [InlineData("sig", true)]
        [InlineData("pwd", true)]
        [InlineData("ConnectionString", true)]
        [InlineData("undoToken", false)]
        [InlineData("assignedto", false)]
        [InlineData("designation", false)]
        [InlineData("tokenized_name", false)]
        [InlineData("signatory", false)]
        [InlineData("entity", false)]
        public void Key_names(string key, bool sensitive)
        {
            Assert.Equal(sensitive, Redactor.IsSensitive(key));
        }

        [Fact]
        public void Undo_token_and_ordinary_fields_survive_redaction()
        {
            var r = Redactor.Redact(JObject.Parse("{\"connection\":\"Dev\",\"undoToken\":\"abc123def456\",\"attributes\":{\"assignedto\":\"x\",\"new_password\":\"p\"}}"));
            Assert.Equal("abc123def456", (string)r["undoToken"]);
            Assert.Equal("x", (string)r["attributes"]["assignedto"]);
            Assert.Equal("***", (string)r["attributes"]["new_password"]);
        }
    }
}
