"""分别导出独立插件及公共契约，在独立目录解压编译，任何一个失败均停止发布。"""
import argparse
from hashlib import sha256
import json
from pathlib import Path
import re
import subprocess
from tempfile import TemporaryDirectory
from zipfile import ZipFile, ZipInfo, ZIP_DEFLATED

ROOT = Path(__file__).resolve().parents[1]


def build(name, avls, output):
    module = "Avls.Life." + name
    project = "src/" + module + "/" + module + ".csproj"
    readme = f"""# {module}

本包提供 .NET 9 类库源码。把下方路径替换为实际位置，在解压目录运行。源码根目录指包含 Avls.Framework 与生成器的 src 目录。

~~~powershell
dotnet build {project} -c Release -p:AvlsSource="C:/path/to/AVLS/src"
~~~

宿主引用该项目并通过 AddPlugin 装配，按需绑定授权来源和接收者。两种插件合装时共用同一份 Avls.Life.Mind.Sdk。
只包含本插件与公共契约，集成演示和完整测试在 LC-Mind 主工程。

- [插件接入](src/{module}/README.md)
- [SDK 公共契约](src/Avls.Life.Mind.Sdk/README.md)
"""
    files = [ROOT / "Directory.Build.props", ROOT / "global.json"]
    for assembly in [module, "Avls.Life.Mind.Sdk"]:
        folder = ROOT / "src" / assembly
        files.extend(sorted(f for f in folder.rglob("*") if f.is_file() and
                            not set(f.relative_to(folder).parts) & {"bin", "obj"} and
                            (f.suffix in {".cs", ".csproj"} or f.name == "README.md")))
    with TemporaryDirectory(prefix="lc-", dir=ROOT / ".artifacts") as folder:
        stage = Path(folder)
        archive = stage / f"LC-{name}-source.zip"
        with ZipFile(archive, "w", compression=ZIP_DEFLATED) as z:
            z.writestr(ZipInfo("README.md"), readme.encode("utf-8"), compress_type=ZIP_DEFLATED)
            for f in files:
                body = f.read_bytes()
                if f.suffix == ".md":
                    body = re.sub(r"\[([^\]]+)\]\(\.\./\.\./([^)]+)\)", r"\1（主工程 \2）",
                                  body.decode("utf-8")).encode("utf-8")
                z.writestr(ZipInfo(f.relative_to(ROOT).as_posix()), body, compress_type=ZIP_DEFLATED)
        clean = stage / "source"
        with ZipFile(archive) as z:
            z.extractall(clean)
        subprocess.run(["dotnet", "build", project, "-c", "Release", "-warnaserror", "-m:1",
                        "--disable-build-servers", "-p:UseSharedCompilation=false",
                        f"-p:AvlsSource={avls}", f"-p:ArtifactsPath={stage / 'build'}"],
                       cwd=clean, check=True)
        blob = archive.read_bytes()
        (output / archive.name).write_bytes(blob)
        return dict(file=archive.name, sha256=sha256(blob).hexdigest(), built=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--avls-source", type=Path, default=ROOT.parent / "src")
    parser.add_argument("--output", type=Path, default=ROOT / "reports")
    args = parser.parse_args()
    args.output.mkdir(exist_ok=True, parents=True)
    (ROOT / ".artifacts").mkdir(exist_ok=True)
    checks = [build(name, args.avls_source.resolve(), args.output) for name in ("Psyche", "Motivation")]
    (args.output / "packages.json").write_text(json.dumps(checks, indent=2), encoding="utf-8")
