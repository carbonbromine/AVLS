"""T20 复核 Activity 中文文档和 Release XML。由仓库根目录的 Release 构建产生输入。"""
import re
from pathlib import Path
from xml.etree import ElementTree

ROOT = Path(__file__).resolve().parents[1]
LIFE = "Avls.Life.Activity"
HAN = re.compile(r"[\u4e00-\u9fff]")


def require(condition, reason):
    if not condition:
        raise ValueError(reason)


def verify_xml(project):
    product = project.stem
    xml = project.parent / "bin" / "Release" / "net9.0" / (product + ".xml")
    members = ElementTree.parse(xml).findall("./members/member")
    require(members, f"{product}: missing XML")
    for member in members:
        name = member.attrib["name"]
        if member.find("inheritdoc") is not None:
            continue
        summary = member.find("summary")
        require(summary is not None and HAN.search("".join(summary.itertext())), f"{name}: summary")
        if product.startswith(LIFE):
            for tag in ("param", "typeparam", "returns", "exception", "remarks"):
                for node in member.findall(tag):
                    require(HAN.search("".join(node.itertext())), f"{name}: {tag}")
            require("TODO" not in "".join(member.itertext()), f"{name}: placeholder")
    print(f"{product}  XML={len(members)}")


def verify_sources(project):
    files = [path for path in project.parent.rglob("*.cs")
             if not {"obj", "bin"}.intersection(path.relative_to(project.parent).parts)]
    require(files, f"{project}: no sources")
    for path in files:
        text = path.read_text(encoding="utf-8-sig")
        lines = text.splitlines()
        require(lines[0].startswith("// ===") and lines[1].startswith("// 模块分层：") and
                lines[2].startswith("// 文件职责：") and lines[3] == lines[0], f"{path}: header")
        require(not re.search(r"Thread\.Sleep|Task\.Delay|DateTime(Offset)?\.Now|#pragma warning|\bnull!|\bTODO\b",
                              text), f"{path}: forbidden pattern")
    print(f"{project.stem}  handwritten={len(files)}")


for folder in ("src", "samples", "tools", "tests"):
    for file in sorted((ROOT / folder).glob("*/*.csproj")):
        if file.stem.startswith(LIFE):
            verify_sources(file)
        if folder != "tests" or file.stem == LIFE + ".Tests":
            verify_xml(file)

docs = sorted((ROOT / "docs/dev").glob("*_dev_doc.md"))
require(len(docs) == 9, "Expected nine module handbooks")
for manual in [*docs, ROOT / "docs/dev/activity.md"]:
    body = manual.read_text(encoding="utf-8-sig")
    require(all(re.search(rf"^## {n}\.", body, re.M) for n in range(1, 9)), f"{manual}: sections")
    require("```mermaid" in body and "```csharp" in body, f"{manual}: diagram or code")
print("Chinese XML, source headers and handbook structure passed.")
