// ============================================================================
// 模块分层：Test - 工程规范、中文注释与同步开发文档门禁测试（Avls.Kernel.Tests.Acceptance）
// 文件职责：全仓库扫描 src/、tests/、samples/ 源码文件头横幅、禁用构造、编译生成的 XML 中文文档、
//           SDK/编译基线配置及九份八要素模块开发手册完整性，守住工程红线门禁。
// ============================================================================

using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Avls.Kernel.Tests.Acceptance;

/// <summary>
/// 验证 AVLS Kernel R4 工程红线、中文文件头、生成 XML 文档与同步开发手册完整性的自动化门禁测试套件。
/// </summary>
public sealed class StandardsAndXmlGateTests
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Avls.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate repository root containing Avls.sln.");
    }

    private static string[] GetHandWrittenCsFiles(string repoRoot)
    {
        string[] roots =
        [
            Path.Combine(repoRoot, "src"),
            Path.Combine(repoRoot, "tests"),
            Path.Combine(repoRoot, "samples"),
            Path.Combine(repoRoot, "tools")
        ];

        return roots
            .Where(Directory.Exists)
            .SelectMany(r => Directory.GetFiles(r, "*.cs", SearchOption.AllDirectories))
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
                        !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>
    /// 验证 <c>src/</c>、<c>tests/</c>、<c>samples/</c> 下全部手写 <c>.cs</c> 文件均具备规范中文分层横幅，
    /// 禁用线程休眠与告警屏蔽指令，且生产与样例代码零非必要空值断言滥用。
    /// </summary>
    [Fact]
    public void SourceFiles_ChineseLayeredHeadersAndBannedConstructs_ShouldPassGate()
    {
        string repoRoot = FindRepoRoot();
        string[] csFiles = GetHandWrittenCsFiles(repoRoot);
        Assert.NotEmpty(csFiles);

        string sleepToken = "Thread" + ".Sleep";
        string delayToken = "Task" + ".Delay";
        string pragmaToken = "#pragma warning" + " disable";
        string nullForgiveToken = "null" + "!";

        foreach (string file in csFiles)
        {
            string relative = Path.GetRelativePath(repoRoot, file).Replace('\\', '/');
            string[] lines = File.ReadAllLines(file);

            Assert.True(lines.Length >= 4, $"File '{relative}' is too short to contain layered banner.");
            Assert.Equal("// ============================================================================", lines[0].TrimEnd());
            Assert.True(lines[1].StartsWith("// 模块分层：", StringComparison.Ordinal), $"File '{relative}' line 2 must start with '// 模块分层：'.");
            Assert.True(lines[2].StartsWith("// 文件职责：", StringComparison.Ordinal), $"File '{relative}' line 3 must start with '// 文件职责：'.");

            string text = string.Join('\n', lines);
            Assert.DoesNotContain(sleepToken, text, StringComparison.Ordinal);
            Assert.DoesNotContain(delayToken, text, StringComparison.Ordinal);
            Assert.DoesNotContain(pragmaToken, text, StringComparison.Ordinal);

            if (relative.StartsWith("src/", StringComparison.Ordinal) ||
                relative.StartsWith("samples/", StringComparison.Ordinal))
            {
                Assert.DoesNotContain(nullForgiveToken, text, StringComparison.Ordinal);
            }
        }
    }

    /// <summary>
    /// 验证编译产出的 <c>Avls.Kernel.xml</c>、<c>Avls.Hosting.xml</c>、<c>Avls.DeviceSimulation.xml</c> 与
    /// <c>Avls.LifeCorePrototype.xml</c> 以及 SDK、生成器与所有独立插件文档完整包含非空中文 <c>&lt;summary&gt;</c> 文档且无 <c>TODO</c> 占位符。
    /// </summary>
    [Fact]
    public void GeneratedXmlDocumentation_KernelAndSamples_ShouldContainCompleteChineseSummaries()
    {
        string baseDir = AppContext.BaseDirectory;
        string[] expectedXmlFiles =
        [
            "Avls.Kernel.xml",
            "Avls.Hosting.xml",
            "Avls.DeviceSimulation.xml",
            "Avls.LifeCorePrototype.xml",
            "Avls.Life.Health.xml",
            "Avls.Life.Work.xml",
            "Avls.Life.Perception.xml",
            "Avls.Life.Attention.xml",
            "Avls.Framework.xml",
            // 生成器不复制给运行时，使用与本次测试配置一致的正式编译输出。
            Path.Combine(FindRepoRoot(), "src", "Avls.Framework.Generators", "bin",
                new DirectoryInfo(baseDir).Parent!.Name, "net9.0", "Avls.Framework.Generators.xml")
        ];

        var cjkRegex = new Regex(@"[\u4e00-\u9fff]", RegexOptions.Compiled);

        foreach (string xmlFileName in expectedXmlFiles)
        {
            string xmlPath = Path.Combine(baseDir, xmlFileName);
            Assert.True(File.Exists(xmlPath), $"Generated XML documentation file not found: {xmlPath}");

            XDocument doc = XDocument.Load(xmlPath);
            XElement[] members = doc.Descendants("member").ToArray();
            Assert.NotEmpty(members);

            foreach (XElement member in members)
            {
                string memberName = member.Attribute("name")?.Value ?? "<unknown>";
                XElement? summary = member.Element("summary");
                if (summary is null && member.Element("inheritdoc") is not null)
                {
                    // 允许显式实现接口契约使用 <inheritdoc/>，前提是下游接口自身具备完整中文 <summary>。
                    continue;
                }

                Assert.True(summary is not null, $"[{xmlFileName}] Member '{memberName}' is missing <summary>.");

                string summaryText = summary!.Value.Trim();
                Assert.False(string.IsNullOrWhiteSpace(summaryText), $"[{xmlFileName}] Member '{memberName}' has empty <summary>.");
                Assert.DoesNotContain("TODO", summaryText, StringComparison.OrdinalIgnoreCase);
                Assert.True(
                    cjkRegex.IsMatch(summaryText),
                    $"[{xmlFileName}] Member '{memberName}' <summary> must be written in Chinese: '{summaryText}'.");
            }
        }
    }

    /// <summary>
    /// 验证 <c>global.json</c> 锁定 .NET 9 SDK、<c>Directory.Build.props</c> 强制启用可空/文档/警告即错误，
    /// 且九份 R4 模块开发手册均存在并完整覆盖八要素模板与 Mermaid 依赖图。
    /// </summary>
    [Fact]
    public void BuildBaselineAndNineModuleDevDocs_ShouldSatisfyEightElementGate()
    {
        string repoRoot = FindRepoRoot();

        // 1. global.json 必须锁定 9.0.x SDK。
        string globalJsonPath = Path.Combine(repoRoot, "global.json");
        Assert.True(File.Exists(globalJsonPath));
        using (JsonDocument json = JsonDocument.Parse(File.ReadAllText(globalJsonPath)))
        {
            string sdkVersion = json.RootElement.GetProperty("sdk").GetProperty("version").GetString() ?? string.Empty;
            Assert.StartsWith("9.0.", sdkVersion, StringComparison.Ordinal);
        }

        // 2. Directory.Build.props 必须强制 Nullable=enable、TreatWarningsAsErrors=true、GenerateDocumentationFile=true。
        string propsPath = Path.Combine(repoRoot, "Directory.Build.props");
        XDocument props = XDocument.Load(propsPath);
        Assert.Equal("net9.0", props.Descendants("TargetFramework").Single().Value.Trim());
        Assert.Equal("enable", props.Descendants("Nullable").Single().Value.Trim());
        Assert.Equal("true", props.Descendants("TreatWarningsAsErrors").Single().Value.Trim());
        Assert.Equal("true", props.Descendants("GenerateDocumentationFile").Single().Value.Trim());

        // 3. 七份模块手册（九份内核手册 + 独立宿主手册）必须全部存在，每份必须包含 ## 1. .. ## 8. 及 Mermaid 图。
        string[] devDocs =
        [
            "docs/dev/primitives_dev_doc.md",
            "docs/dev/state_dev_doc.md",
            "docs/dev/transactions_dev_doc.md",
            "docs/dev/dispatch_dev_doc.md",
            "docs/dev/scheduling_dev_doc.md",
            "docs/dev/execution_dev_doc.md",
            "docs/dev/hosting_dev_doc.md",
            "docs/dev/framework_dev_doc.md",
            "docs/dev/framework_generators_dev_doc.md"
        ];

        foreach (string relPath in devDocs)
        {
            string fullPath = Path.Combine(repoRoot, relPath);
            Assert.True(File.Exists(fullPath), $"Missing module dev-doc: {relPath}");
            string content = File.ReadAllText(fullPath);

            Assert.Contains("```mermaid", content, StringComparison.Ordinal);
            for (int section = 1; section <= 8; section++)
            {
                Assert.True(
                    Regex.IsMatch(content, $@"(?m)^##\s+{section}\."),
                    $"Dev-doc '{relPath}' is missing section '## {section}.'.");
            }
        }
    }
}
