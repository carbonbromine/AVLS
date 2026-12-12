// ============================================================================
// 模块分层：编译期 - Avls.Framework.Generators
// 文件职责：核验插件成员、能力签名和递归数据形状，拒绝明显跨层访问与直接调用注册处理器。
// ============================================================================

using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Avls.Framework.Generators;

/// <summary>保存单个插件的诊断和名称集合，不跨编译共享可变状态。</summary>
internal sealed class PluginChecks
{
    private readonly HashSet<string> _names = new(StringComparer.OrdinalIgnoreCase);
    internal List<Diagnostic> Diagnostics { get; } = [];

    // 错误代码按修复位置划分。诊断消息只附着到源码符号，不拼接未经转义的 C# 片段。
    private void Error(Location? location, string code, string message)
    {
        var descriptor = new DiagnosticDescriptor(code, "无效的 AVLS 插件声明", "{0}",
            "AVLS", DiagnosticSeverity.Error, isEnabledByDefault: true);
        Diagnostics.Add(Diagnostic.Create(descriptor, location, message));
    }

    private void Error(ISymbol symbol, string code, string message) =>
        Error(symbol.Locations.FirstOrDefault(), code, message);

    private static AttributeData? Attribute(ISymbol symbol, string name) =>
        symbol.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == name);

    private static string? Argument(AttributeData? attribute) =>
        attribute?.ConstructorArguments.FirstOrDefault().Value as string;

    private static object? Option(AttributeData attribute, string name) =>
        attribute.NamedArguments.FirstOrDefault(kv => kv.Key == name).Value.Value;

    private static bool IsInfrastructure(ISymbol? symbol) =>
        symbol?.ContainingAssembly?.Name is "Avls.Kernel" or "Avls.Hosting";

    private static bool IsHandler(IMethodSymbol method) =>
        Attribute(method, "Avls.Framework.TransactionAttribute") is not null ||
        Attribute(method, "Avls.Framework.QueryAttribute") is not null;

    internal static bool IsState(IFieldSymbol field) => !field.IsImplicitlyDeclared &&
        field.Type is INamedTypeSymbol { Arity: 1, Name: "StateRef" } state &&
        state.ContainingNamespace.ToDisplayString() == "Avls.Framework";

    internal void ValidateClass(INamedTypeSymbol plugin, Compilation compilation, CancellationToken cancel)
    {
        if (plugin.IsGenericType || plugin.IsAbstract || plugin.IsRecord ||
            plugin.TypeKind != TypeKind.Class || plugin.ContainingType is not null || plugin.IsFileLocal ||
            !plugin.AllInterfaces.Any(i => i.ToDisplayString() == "Avls.Framework.IAvlsPlugin"))
        {
            Error(plugin, "AVLS001", "插件须为实现 IAvlsPlugin 的顶层非泛型 partial class。");
        }

        // 1. 扫描全部分部声明，按语义模型中的程序集归属判断。别名、完全限定名和静态导入使用同一规则。
        foreach (var part in plugin.DeclaringSyntaxReferences)
        {
            if (part.GetSyntax(cancel) is not ClassDeclarationSyntax syntax ||
                !syntax.Modifiers.Any(SyntaxKind.PartialKeyword))
            {
                Error(plugin, "AVLS001", "插件的所有声明均须包含 partial。");
                continue;
            }
            var model = compilation.GetSemanticModel(syntax.SyntaxTree);
            foreach (var node in syntax.DescendantNodes().OfType<SimpleNameSyntax>())
            {
                var symbol = model.GetSymbolInfo(node, cancel).Symbol;
                if (IsInfrastructure(symbol))
                {
                    Error(node.GetLocation(), "AVLS006", "插件不能直接使用内核或宿主类型，请改用受限 SDK。");
                }
            }

            // 2. 直接方法调用跳过触发权限、执行帧和返回值校验。允许 nameof 与普通纯辅助函数。
            foreach (var node in syntax.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (model.GetSymbolInfo(node, cancel).Symbol is IMethodSymbol target && IsHandler(target))
                {
                    Error(node.GetLocation(), "AVLS007", "请通过当前上下文调用已注册处理器。");
                }
            }
        }
    }

    internal void ValidateState(IFieldSymbol field)
    {
        if (!field.IsReadOnly || field.NullableAnnotation == NullableAnnotation.Annotated)
        {
            Error(field, "AVLS008", "StateRef 必须为非空 readonly 字段，不能在运行期替换。");
        }

        ValidateType(((INamedTypeSymbol)field.Type).TypeArguments[0], field);
    }

    internal Handler? TryReadMethod(IMethodSymbol method)
    {
        var command = Attribute(method, "Avls.Framework.TransactionAttribute");
        var query = Attribute(method, "Avls.Framework.QueryAttribute");
        var availability = Attribute(method, "Avls.Framework.AvailableWhenAttribute");
        bool exported = Attribute(method, "Avls.Framework.ExportAttribute") is not null;
        var marker = command ?? query;
        if (marker is null)
        {
            if (exported || availability is not null)
            {
                Error(method, "AVLS002", "导出和可用性标记必须绑定事务或查询。");
            }
            return null;
        }

        // 1. 回调的生命周期受当前同步执行帧约束。异步、可选参数与引用传递均会破坏固定载荷契约。
        var context = query is null ? "Avls.Framework.PluginTransactionContext" : "Avls.Framework.PluginQueryContext";
        if ((command is not null && query is not null) || method.MethodKind != MethodKind.Ordinary ||
            method.IsGenericMethod || method.IsAsync || method.IsAbstract || method.IsExtern ||
            method.ReturnsByRef || method.ReturnsByRefReadonly ||
            method.Parameters.FirstOrDefault()?.Type.ToDisplayString() != context ||
            method.Parameters.Any(p => p.RefKind != RefKind.None || p.IsOptional || p.IsParams) ||
            method.ReturnType.ContainingNamespace?.ToDisplayString() == "System.Threading.Tasks")
        {
            Error(method, "AVLS002", $"处理器须为同步非泛型方法，首参数是 {context}，不支持 ref、params 或默认参数。");
            return null;
        }

        // 2. 公共名称和参数名都按最终线上名称去重，避免多个 CLR 参数解码到同一字段。
        var name = Argument(marker) ?? "";
        var description = Option(marker, "Description") as string ?? "";
        if (string.IsNullOrWhiteSpace(name) || !_names.Add((query is null ? "command:" : "query:") + name))
        {
            Error(method, "AVLS003", "能力名称为空或与本插件的其他名称冲突。");
        }
        if (exported && string.IsNullOrWhiteSpace(description))
        {
            Error(method, "AVLS004", "公开能力须提供 Description 描述。");
        }
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var parameter in method.Parameters.Skip(1))
        {
            if (!keys.Add(JsonNamingPolicy.CamelCase.ConvertName(parameter.Name)))
            {
                Error(parameter, "AVLS003", "参数转换为 camelCase 后重名。");
            }
            if (exported && string.IsNullOrWhiteSpace(
                    Argument(Attribute(parameter, "System.ComponentModel.DescriptionAttribute"))))
            {
                Error(parameter, "AVLS004", "公开业务参数须提供 System.ComponentModel.Description 描述。");
            }
            ValidateType(parameter.Type, parameter);
        }
        if (!method.ReturnsVoid)
        {
            ValidateType(method.ReturnType, method);
        }

        // 3. 可用性永远在被调方的只读视图求值，禁止通过事务方法或错误的上下文签名伪装谓词。
        var predicate = Argument(availability) is { } key ?
            method.ContainingType.GetMembers(key).OfType<IMethodSymbol>().FirstOrDefault(m =>
                !m.IsAsync && !m.IsGenericMethod && m.ReturnType.SpecialType == SpecialType.System_Boolean &&
                m.Parameters.Length == 1 && m.Parameters[0].RefKind == RefKind.None &&
                m.Parameters[0].Type.ToDisplayString() == "Avls.Framework.PluginReadContext") : null;
        if (availability is not null && (!exported || predicate is null))
        {
            Error(method, "AVLS009", "可用性须用于导出能力，谓词签名为 bool 方法名(PluginReadContext context)。");
        }
        int modes = Convert.ToInt32(Option(marker, "Modes") ?? 2);
        if (query is null && (modes <= 0 || (modes & ~15) != 0))
        {
            Error(method, "AVLS002", "事务触发模式须包含明确的命令入口，不能声明 Query。");
        }
        // 4. NamedArguments 只包含源码实际写出的选项。缺省与显式 false 在旧内核的效果相同，
        //    在严格模型装配中却有不同的声明责任。编译期尚无主体信息，只提示风险并保留原声明。
        bool? consumable = Option(marker, "Consumable") as bool?;
        if (command is not null && exported && predicate is not null && (modes & (1 | 4)) != 0 &&
            consumable is null)
        {
            var risk = new DiagnosticDescriptor("AVLS010", "动态入口未声明拒绝策略",
                "动态导出命令 {0} 可执行或排期，严格装配须显式指定 Consumable。",
                "AVLS", DiagnosticSeverity.Info, isEnabledByDefault: true);
            Diagnostics.Add(Diagnostic.Create(risk, method.Locations.FirstOrDefault(), name));
        }
        return new Handler(method, query is not null, name, description, modes, consumable, exported, predicate);
    }

    private void ValidateType(ITypeSymbol type, ISymbol member)
    {
        var stack = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        var visited = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        if (!Supported(type, stack, visited))
        {
            Error(member, "AVLS005", $"类型 {type} 含不支持的契约、循环引用、重名属性或超深嵌套。");
        }
    }

    private static bool Supported(
        ITypeSymbol type, HashSet<ITypeSymbol> stack, HashSet<ITypeSymbol> visited)
    {
        // 递归栈与已完成集合分离，既拒绝循环，又不会因为同一 DTO 出现在多个参数中而误报。
        if (stack.Count >= 16 || IsInfrastructure(type)) return false;
        if (visited.Contains(type)) return true;
        if (!stack.Add(type)) return false;
        bool supported = CheckShape(type, stack, visited);
        stack.Remove(type);
        if (supported) visited.Add(type);
        return supported;
    }

    private static bool CheckShape(
        ITypeSymbol type, HashSet<ITypeSymbol> stack, HashSet<ITypeSymbol> visited)
    {
        if (type.SpecialType is SpecialType.System_String or SpecialType.System_Int32 or
            SpecialType.System_Int64 or SpecialType.System_Single or SpecialType.System_Double or
            SpecialType.System_Boolean) return true;
        if (type is IArrayTypeSymbol array)
        {
            return array.IsSZArray && Supported(array.ElementType, stack, visited);
        }
        if (type is not INamedTypeSymbol named || named.IsRefLikeType || named.IsAbstract ||
            named.TypeKind is not (TypeKind.Class or TypeKind.Struct or TypeKind.Enum) ||
            !CompatibleAnnotations(type)) return false;
        if (named.TypeKind == TypeKind.Enum) return true;
        if (named.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T ||
            named.OriginalDefinition.ToDisplayString() == "System.Collections.Generic.List<T>")
        {
            return Supported(named.TypeArguments[0], stack, visited);
        }
        if (named.IsGenericType || named.SpecialType != SpecialType.None ||
            named.ContainingAssembly?.Name is "Avls.Framework" or "System.Private.CoreLib" or "System.Runtime" ||
            named.BaseType?.SpecialType is not (SpecialType.System_Object or SpecialType.System_ValueType)) return false;

        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in named.GetMembers().Where(m =>
                     !m.IsStatic && m.DeclaredAccessibility == Accessibility.Public))
        {
            if (field is IFieldSymbol) return false;
            if (field is not IPropertySymbol property) continue;
            if (property.IsIndexer || property.GetMethod?.DeclaredAccessibility != Accessibility.Public ||
                !CompatibleAnnotations(property)) return false;
            var name = Argument(Attribute(property, "System.Text.Json.Serialization.JsonPropertyNameAttribute"))
                       ?? JsonNamingPolicy.CamelCase.ConvertName(property.Name);
            if (!keys.Add(name) || !Supported(property.Type, stack, visited)) return false;
        }
        return keys.Count is > 0 and <= 64;
    }

    private static bool CompatibleAnnotations(ISymbol symbol) =>
        !symbol.GetAttributes().Any(a =>
            a.AttributeClass?.ContainingNamespace.ToDisplayString() == "System.Text.Json.Serialization" &&
            a.AttributeClass.Name is not ("JsonPropertyNameAttribute" or "JsonConstructorAttribute"));
}
