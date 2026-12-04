// ============================================================================
// 模块分层：Layer 1 - Kernel 程序集元数据（Avls.Kernel）
// 文件职责：声明 Avls.Kernel 程序集对官方验收测试程序集 Avls.Kernel.Tests 的内部可见性，
//           仅用于构造版本号/序号极值溢出与内部索引不变式测试，不暴露任何不安全公开写入口。
// ============================================================================

using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("Avls.Kernel.Tests")]
