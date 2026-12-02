using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using Xunit;

namespace Scio.Core.Tests
{
    public sealed class ManifestValidationTests
    {
        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

        private static string FindRepoRoot()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "Directory.Build.props")) &&
                    Directory.Exists(Path.Combine(dir.FullName, "build")))
                {
                    return dir.FullName;
                }
                dir = dir.Parent;
            }
            throw new DirectoryNotFoundException("Could not locate repository root from " + AppContext.BaseDirectory);
        }

        private static string ExpandPascalString(string expression, IDictionary<string, string> substitutions)
        {
            var sb = new StringBuilder();
            var lines = expression.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
            foreach (var rawLine in lines)
            {
                string line = rawLine.Trim();
                if (string.IsNullOrWhiteSpace(line)) continue;

                foreach (var kv in substitutions)
                {
                    line = line.Replace(kv.Key, "'" + kv.Value + "'");
                }

                foreach (Match m in Regex.Matches(line, "'((?:[^']|'')*)'|#13#10"))
                {
                    if (m.Value == "#13#10")
                    {
                        sb.Append("\r\n");
                    }
                    else
                    {
                        sb.Append(m.Groups[1].Value.Replace("''", "'"));
                    }
                }
            }
            return sb.ToString();
        }

        private static XmlDocument AssertValidStrictUtf8Xml(string xml, string expectedRoot)
        {
            byte[] bytes = StrictUtf8.GetBytes(xml);
            string decoded = StrictUtf8.GetString(bytes);

            var doc = new XmlDocument();
            doc.LoadXml(decoded);
            Assert.NotNull(doc.DocumentElement);
            Assert.Equal(expectedRoot, doc.DocumentElement!.LocalName);
            return doc;
        }

        [Fact]
        public void InnoSetupScript_WritesManifestsAsUtf8_NotAnsi()
        {
            string issPath = Path.Combine(FindRepoRoot(), "build", "sutra-revit-mcp.iss");
            string issText = StrictUtf8.GetString(File.ReadAllBytes(issPath));

            Assert.DoesNotMatch(
                @"SaveStringToFile\s*\([^;\r\n]*(ManifestXml|PkgXml|PackageContents\.xml|ScioRevitMcp\.addin)",
                issText);
            Assert.Contains("Utf8Encode(", issText, StringComparison.Ordinal);
        }

        [Fact]
        public void InnoSetupScript_CadPackageContentsTemplate_IsWellFormedUtf8Xml()
        {
            string issPath = Path.Combine(FindRepoRoot(), "build", "sutra-revit-mcp.iss");
            string issText = StrictUtf8.GetString(File.ReadAllBytes(issPath));

            var compMatch = Regex.Match(issText, @"ComponentsXml\s*:=\s*ComponentsXml\s*\+\s*(.*?);\r?\n", RegexOptions.Singleline);
            var pkgMatch = Regex.Match(issText, @"PkgXml\s*:=\s*(.*?);\r?\n", RegexOptions.Singleline);
            Assert.True(compMatch.Success, "ComponentsXml assignment not found in sutra-revit-mcp.iss");
            Assert.True(pkgMatch.Success, "PkgXml assignment not found in sutra-revit-mcp.iss");

            string components = ExpandPascalString(compMatch.Groups[1].Value, new Dictionary<string, string>
            {
                ["YearStr"] = "2025",
                ["SeriesIds[I]"] = "R25.0",
                ["{#AppVersion}"] = "1.4.0"
            });

            string pkgXml = ExpandPascalString(pkgMatch.Groups[1].Value, new Dictionary<string, string>
            {
                ["ComponentsXml"] = components,
                ["{#AppVersion}"] = "1.4.0"
            });

            var doc = AssertValidStrictUtf8Xml(pkgXml, "ApplicationPackage");
            var entry = doc.SelectSingleNode("/ApplicationPackage/Components/ComponentEntry");
            Assert.NotNull(entry);
            Assert.Equal("./Contents/2025/Scio.Cad.dll", entry!.Attributes?["ModuleName"]?.Value);
        }

        [Fact]
        public void InnoSetupScript_RevitAddinTemplate_IsWellFormedUtf8Xml()
        {
            string issPath = Path.Combine(FindRepoRoot(), "build", "sutra-revit-mcp.iss");
            string issText = StrictUtf8.GetString(File.ReadAllBytes(issPath));

            var revitMatch = Regex.Match(issText, @"ManifestXml\s*:=\s*(.*?);\r?\n", RegexOptions.Singleline);
            Assert.True(revitMatch.Success, "ManifestXml assignment not found in sutra-revit-mcp.iss");

            string xml = ExpandPascalString(revitMatch.Groups[1].Value, new Dictionary<string, string>
            {
                ["XmlEscape(AddBackslash(PayloadDir) + 'Scio.Revit.Host.dll')"] =
                    @"C:\Users\Jos" + "\u00E9" + @" &amp; Co\AppData\Roaming\Autodesk\Revit\Addins\2025\Scio\Scio.Revit.Host.dll"
            });

            var doc = AssertValidStrictUtf8Xml(xml, "RevitAddIns");
            Assert.NotNull(doc.SelectSingleNode("/RevitAddIns/AddIn/Assembly"));
            Assert.NotNull(doc.SelectSingleNode("/RevitAddIns/AddIn/AddInId"));
        }

        [Fact]
        public void PowerShellInstallers_ManifestTemplates_AreWellFormedUtf8Xml()
        {
            string root = FindRepoRoot();

            string cadScript = StrictUtf8.GetString(File.ReadAllBytes(Path.Combine(root, "scripts", "install-cad.ps1")));
            var cadHere = Regex.Match(cadScript, @"\$pkgXml\s*=\s*@""\r?\n(.*?)\r?\n""@", RegexOptions.Singleline);
            Assert.True(cadHere.Success, "$pkgXml here-string not found in scripts/install-cad.ps1");
            string sampleComp = "  <Components Description=\"Sutra CAD 2025 (AutoCAD &amp; Civil 3D)\">\r\n" +
                                "    <RuntimeRequirements OS=\"Win64\" Platform=\"AutoCAD|AutoCAD*|Civil3D\" SeriesMin=\"R25.0\" SeriesMax=\"R25.0\" />\r\n" +
                                "    <ComponentEntry AppName=\"SutraCad\" Version=\"1.0.0\" ModuleName=\"./Contents/2025/Scio.Cad.dll\" LoadOnAutoCADStartup=\"True\" />\r\n" +
                                "  </Components>";
            AssertValidStrictUtf8Xml(
                cadHere.Groups[1].Value.Replace("$($componentsXml.ToString().TrimEnd())", sampleComp),
                "ApplicationPackage");

            string revitScript = StrictUtf8.GetString(File.ReadAllBytes(Path.Combine(root, "install.ps1")));
            var revitHere = Regex.Match(revitScript, @"\$manifest\s*=\s*@""\r?\n(.*?)\r?\n""@", RegexOptions.Singleline);
            Assert.True(revitHere.Success, "$manifest here-string not found in install.ps1");
            AssertValidStrictUtf8Xml(
                revitHere.Groups[1].Value.Replace("$escapedAssembly", @"C:\Users\Jos" + "\u00E9" + @"\AppData\Roaming\Autodesk\Revit\Addins\2025\Scio\Scio.Revit.Host.dll"),
                "RevitAddIns");
        }
    }
}
