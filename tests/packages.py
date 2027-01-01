"""用本次构建的包在仓库外编译四个示例。执行前需要还原锁文件并生成 Release 程序集。"""
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
from xml.etree import ElementTree
from zipfile import ZipFile

ROOT = Path(__file__).resolve().parents[1]
DOTNET = os.environ.get("DOTNET", "dotnet")
VERSION = ElementTree.parse(ROOT / "Directory.Build.props").findtext(".//OrbitPackageVersion")
EXAMPLES = {
    "OrbitHub.Client": ("DemoClient", set()),
    "OrbitHub.Extensions": ("OrdersApi", {
        "OrbitHub.Client", "YamlDotNet", "Microsoft.Extensions.Hosting.Abstractions", "Microsoft.Extensions.Http",
        *(f"Microsoft.Extensions.Configuration.{name}" for name in ("Binder", "Json", "Xml"))}),
    "OrbitHub.Yarp": ("YarpGateway", {"OrbitHub.Client", "Yarp.ReverseProxy"}),
    "OrbitHub.Ocelot": ("OcelotGateway", {"OrbitHub.Client", "Ocelot", "Microsoft.AspNetCore.Mvc.NewtonsoftJson"}),
}


def run(directory, *args):
    subprocess.run([DOTNET, *args, "-m:1"], cwd=directory, check=True)


def project_name(package):
    # 包名使用 OrbitHub，项目、程序集和命名空间仍是 Orbit。
    return package.replace("OrbitHub.", "Orbit.")


def check_package(package, path, expected):
    assembly = project_name(package)
    with ZipFile(path) as archive:
        for name in ("README.md", f"lib/net10.0/{assembly}.dll", f"lib/net10.0/{assembly}.xml"):
            if not archive.read(name):
                raise ValueError(f"{package} 缺少内容 {name}")
        manifest = ElementTree.fromstring(archive.read(f"{package}.nuspec"))
        # 发布到公共源后不能修改，缺少许可证时调用方无权使用。
        if manifest.findtext(".//{*}license") != "MIT":
            raise ValueError(f"{package} 没有声明许可证")
        dependencies = {item.get("id"): item.get("version") for item in manifest.findall(".//{*}dependency")}
        if set(dependencies) != expected or dependencies.get("OrbitHub.Client", VERSION) != VERSION:
            raise ValueError(f"{package} 的依赖与预期不符 {dependencies}")


def copy_dependencies(package, feed):
    # 仅复用锁定还原实际选中的第三方包。消费端使用新的包缓存，防止同版本旧包掩盖打包错误。
    assets = ROOT / "src" / project_name(package) / "obj/project.assets.json"
    graph = json.loads(assets.read_text(encoding="utf-8-sig"))
    for library in graph["libraries"].values():
        if library["type"] != "package":
            continue
        candidates = [file for folder in graph["packageFolders"]
                      for file in (Path(folder) / library["path"]).glob("*.nupkg")]
        if not candidates:
            raise FileNotFoundError(library["path"])
        shutil.copyfile(candidates[0], feed / candidates[0].name)


def compile_consumer(tmp, package, example):
    # 只复制示例的手写源码和路由文件，避免继承仓库 props、项目引用或编译产物。
    directory = tmp / example
    directory.mkdir()
    for pattern in ("*.cs", "ocelot.json"):
        for source in (ROOT / "examples" / example).glob(pattern):
            shutil.copy(source, directory)
    sdk = "Microsoft.NET.Sdk" if package == "OrbitHub.Client" else "Microsoft.NET.Sdk.Web"
    (directory / f"{example}.csproj").write_text(f"""<Project Sdk="{sdk}">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <OutputType>Exe</OutputType>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="{package}" Version="{VERSION}" />
  </ItemGroup>
</Project>
""", encoding="utf-8")
    run(directory, "restore", "--source", tmp / "feed", "--packages", tmp / "cache")
    run(directory, "build", "--no-restore", "-c", "Release")


def verify(tmp):
    feed = tmp / "feed"
    run(ROOT, "pack", "Orbit.slnx", "--no-build", "-c", "Release", "-o", feed)
    packages = {package: feed / f"{package}.{VERSION}.nupkg" for package in EXAMPLES}
    if set(packages.values()) != set(feed.glob("*.nupkg")):
        raise ValueError(f"打包产物不符 {list(feed.glob('*.nupkg'))}")
    for package, (example, expected) in EXAMPLES.items():
        check_package(package, packages[package], expected)
        copy_dependencies(package, feed)
        compile_consumer(tmp, package, example)


if __name__ == "__main__":
    with tempfile.TemporaryDirectory() as location:
        verify(Path(location))
