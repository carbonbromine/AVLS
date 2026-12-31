// ============================================================================
// 模块分层：Test / 工程验收（Avls.Life.Mind.Tests）
// 文件职责：验证手写源码分层、编译结果中文文档和八节模块手册，独立于业务场景断言。
//           覆盖范围限本解决方案。原项目由自己的测试程序集和依赖检查脚本验收。
// ============================================================================

using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace Avls.Life.Mind.Tests;

/// <summary>对照原项目中文注释与工程规范，对 Mind 的实际构建产物执行四组验收。</summary>
/// <remarks>只读源码、配置和输出目录。缺少生成文件会令测试失败，不以之前的报告推断本次通过。</remarks>
public sealed class EngineeringStandardsTests
{
    // 从当前测试程序集逐级定位，避免命令行所在目录决定被扫描的工作树。
    private static string FindRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "LC-Mind.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("未找到 LC-Mind.slnx，必须在本项目内执行工程验收。");
    }

    /// <summary>遍历实际手写文件，检查分层标记、禁用的睡眠、告警屏蔽和生产空值占位。</summary>
    [Fact]
    public void SourceFilesHaveLayerAndResponsibility()
    {
        var root = FindRoot();
        foreach (var directory in new[] { "src", "tests", "tools", "samples" })
        {
            var path = Path.Combine(root, directory);
            if (!Directory.Exists(path)) continue;
            foreach (var file in Directory.EnumerateFiles(path, "*.cs", SearchOption.AllDirectories))
            {
                // 1. 排除编译输出。不能依靠手写文件中的标志或命名绕过检查。
                var local = Path.GetRelativePath(root, file).Replace('\\', '/');
                if (local.Split('/').Any(segment => segment is "bin" or "obj")) continue;
                var lines = File.ReadAllLines(file);
                Assert.True(lines.Length >= 4 && lines[0].TrimEnd() == "// " + new string('=', 76)
                    && lines[1].StartsWith("// 模块分层：", StringComparison.Ordinal)
                    && lines[2].StartsWith("// 文件职责：", StringComparison.Ordinal), local);
                // 2. 禁止通过现实时间驱动测试或局部压制编译警告。词串分开写以便自检。
                var text = string.Join('\n', lines);
                foreach (var banned in new[] { "Thread" + ".Sleep", "Task" + ".Delay", "#pragma warning" + " disable" })
                    Assert.DoesNotContain(banned, text, StringComparison.Ordinal);
                if (directory is "src" or "samples")
                    Assert.DoesNotContain("null" + "!", text, StringComparison.Ordinal);
            }
        }
    }

    /// <summary>逐项校验所有程序集实际生成的文档，拒绝空摘要、占位内容和缺少中文的标签。</summary>
    [Fact]
    public void CompiledDocumentationContainsChineseContracts()
    {
        foreach (var assembly in new[] { "Avls.Life.Mind", "Avls.Life.Mind.Framework", "Simulation",
                     "Avls.Life.Mind.Sdk", "Avls.Life.Mind.Proposals", "Avls.Life.Psyche",
                     "Avls.Life.Motivation", "Integration", "Avls.Life.Mind.Tests" })
        {
            // 1. 项目引用会把依赖的 XML 一起复制到测试宿主，以当前程序集目录为准。
            var path = Path.Combine(AppContext.BaseDirectory, assembly + ".xml");
            Assert.True(File.Exists(path), path);
            var document = XDocument.Load(path);
            var members = document.Descendants("member").ToArray();
            Assert.NotEmpty(members);
            Assert.Equal(assembly, document.Descendants("assembly").Single().Element("name")?.Value);
            // 2. 生成器与编译器可能复制 record 的文档。逐条检查，避免只验证类型而漏掉属性。
            foreach (var member in members)
            {
                var name = member.Attribute("name")?.Value;
                Assert.True(member.Element("summary") != null, name);
                foreach (var element in member.Elements().Where(e => e.Name.LocalName is
                             "summary" or "param" or "typeparam" or "remarks" or "returns" or "value" or "exception"))
                {
                    Assert.True(Regex.IsMatch(element.Value, @"[\u4e00-\u9fff]"), $"{name} / {element.Name}");
                    Assert.DoesNotContain("TODO", element.Value, StringComparison.OrdinalIgnoreCase);
                }
            }
        }
    }

    /// <summary>按程序集元数据复核运行依赖，避免核心接触框架，或桥接层绕过框架直连行为实现。</summary>
    [Fact]
    public void ProductionAssembliesRespectBoundaries()
    {
        // 1. 只看直接装配引用。框架自身对驱动和宿主的依赖不属于插件的直接调用。
        static string[] Dependencies(string name) => Assembly.Load(new AssemblyName(name)).GetReferencedAssemblies()
            .Select(a => a.Name).OfType<string>().Where(n => n.StartsWith("Avls.", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal).ToArray();

        // 2. 纯计算与公共契约无运行依赖，外部插件只使用框架和契约，不互引实现。
        Assert.Empty(Dependencies("Avls.Life.Mind"));
        Assert.Empty(Dependencies("Avls.Life.Mind.Sdk"));
        Assert.Equal(new[] { "Avls.Life.Mind", "Avls.Life.Mind.Sdk" }, Dependencies("Avls.Life.Mind.Proposals"));
        Assert.Equal(new[] { "Avls.Framework", "Avls.Life.Mind", "Avls.Life.Mind.Proposals", "Avls.Life.Mind.Sdk" },
            Dependencies("Avls.Life.Mind.Framework"));
        foreach (var plugin in new[] { "Avls.Life.Psyche", "Avls.Life.Motivation" })
            Assert.Equal(new[] { "Avls.Framework", "Avls.Life.Mind.Sdk" }, Dependencies(plugin));
        Assert.Contains("Avls.Life.Activity", Dependencies("Integration"));
    }

    /// <summary>检查 SDK、编译配置与三份开发手册，示例的实际编译另由验收脚本执行。</summary>
    [Fact]
    public void BuildAndDevelopmentHandbooksMatchTheStandard()
    {
        var root = FindRoot();
        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "global.json")));
        var sdk = json.RootElement.GetProperty("sdk");
        Assert.Equal("9.0.100", sdk.GetProperty("version").GetString());
        Assert.Equal("latestFeature", sdk.GetProperty("rollForward").GetString());
        var props = XDocument.Load(Path.Combine(root, "Directory.Build.props"));
        Assert.Equal("net9.0", props.Descendants("TargetFramework").Single().Value);
        Assert.Equal("enable", props.Descendants("Nullable").Single().Value);
        Assert.Equal("true", props.Descendants("GenerateDocumentationFile").Single().Value);
        Assert.Equal("true", props.Descendants("TreatWarningsAsErrors").Single().Value);
        foreach (var file in new[] { "mind_dev_doc.md", "mind_framework_dev_doc.md", "external_mind_dev_doc.md" })
        {
            var text = File.ReadAllText(Path.Combine(root, "docs", "dev", file));
            Assert.Contains("```mermaid", text, StringComparison.Ordinal);
            Assert.Contains("```csharp", text, StringComparison.Ordinal);
            Assert.Equal(Enumerable.Range(1, 8).Select(i => i.ToString()),
                Regex.Matches(text, @"(?m)^##\s+(\d+)\.").Select(m => m.Groups[1].Value));
        }
    }
}
