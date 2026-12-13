"""XML and package staging for the Linux development scripts."""

import hashlib
from pathlib import Path
import shutil
import sys
from tempfile import TemporaryDirectory
import xml.etree.ElementTree as ET


ROOT = Path(__file__).resolve().parent.parent
PACKAGE_NAME = "EnhancedReactorAIMod"


def write_xml(tree, path):
    tree.write(path, encoding="utf-8", xml_declaration=True)


def stage_package(destination, configuration, server_only=False, include_windows=False):
    destination.parent.mkdir(parents=True, exist_ok=True)
    with TemporaryDirectory(dir=destination.parent) as temporary:
        staging = Path(temporary) / PACKAGE_NAME
        shutil.copytree(ROOT / "mod", staging, ignore=shutil.ignore_patterns("Logs"))
        plugin_path = staging / "PluginInfo.xml"
        plugin = ET.parse(plugin_path)
        for entry in plugin.findall("MainAssemblyInfo"):
            platform = entry.attrib["platforms"]
            target = entry.attrib["targets"]
            if (platform == "Windows" and not include_windows) or (server_only and target != "Server"):
                plugin.getroot().remove(entry)
                continue
            assembly = staging / entry.attrib["assemblypath"].removeprefix("%ModDir%/")
            assembly.parent.mkdir(parents=True, exist_ok=True)
            output = ROOT / "src" / target / "bin" / platform / configuration / "net8.0"
            shutil.copy2(output / assembly.name, assembly)
            if configuration == "Debug":
                symbols = assembly.with_suffix(".pdb")
                shutil.copy2(output / symbols.name, symbols)
        if not include_windows:
            write_xml(plugin, plugin_path)

        if destination.is_symlink() or (destination.exists() and not destination.is_dir()):
            raise SystemExit(f"Not a regular package directory: {destination}")
        if destination.exists():
            shutil.rmtree(destination)
        staging.rename(destination)


def install(package, local_mods):
    if not local_mods.is_dir():
        raise SystemExit(f"LocalMods directory not found: {local_mods}")
    destination = local_mods / PACKAGE_NAME
    if destination.is_symlink() or (destination.exists() and not destination.is_dir()):
        raise SystemExit(f"Not a regular package directory: {destination}")
    filelist = destination / "filelist.xml"
    manifest = ET.parse(package / "filelist.xml")
    if filelist.is_file():
        existing = ET.parse(filelist).getroot()
        dependency = existing.find("Dependency[@identifier='enhancedreactors'][@ids='3045796581']")
        if existing.get("name") != manifest.getroot().get("name") and dependency is None:
            raise SystemExit(f"The existing package does not match this addon: {filelist}")
        workshop_id = existing.get("steamworkshopid")
        if workshop_id and workshop_id != "0":
            manifest.getroot().set("steamworkshopid", workshop_id)
    shutil.copytree(package, destination, dirs_exist_ok=True)
    write_xml(manifest, filelist)
    print(f"Installed: {destination}")


def stage_scenario(game, dependency, mode):
    version = ET.parse(ROOT / "mod/filelist.xml").getroot().attrib["gameversion"]
    test_root = ROOT / "artifacts/scenarios/Linux" / mode / version
    test_root.mkdir(parents=True, exist_ok=True)
    for folder in ("Content", "Data"):
        shutil.copytree(game / folder, test_root / folder, dirs_exist_ok=True)
    manifest_hash = hashlib.sha256((dependency / "filelist.xml").read_bytes()).hexdigest()[:12]
    dependency_folder = f"LocalMods/EnhancedReactors-{manifest_hash}"
    shutil.copytree(dependency, test_root / dependency_folder, dirs_exist_ok=True)
    stage_package(test_root / "LocalMods" / PACKAGE_NAME, "Release", server_only=(mode == "server-only"))

    saves = test_root / "Saves"
    (saves / "Multiplayer").mkdir(parents=True, exist_ok=True)
    config = ET.Element("config", version=version, language="English", savepath=str(saves))
    packages = ET.SubElement(config, "contentpackages")
    ET.SubElement(packages, "corepackage", path="Content/ContentPackages/Vanilla.xml")
    regular = ET.SubElement(packages, "regularpackages")
    ET.SubElement(regular, "package", path=f"{dependency_folder}/filelist.xml")
    ET.SubElement(regular, "package", path=f"LocalMods/{PACKAGE_NAME}/filelist.xml")
    write_xml(ET.ElementTree(config), test_root / "config_player.xml")
    (test_root / ".reactor-ai-test").write_text("Enhanced Reactor AI test environment\n", encoding="ascii")
    print(test_root)


if __name__ == "__main__":
    command, *args = sys.argv[1:]
    if command == "property":
        props = ROOT / "Directory.Build.local.props"
        if props.is_file():
            print(ET.parse(props).getroot().findtext(f"PropertyGroup/{args[0]}", "").strip())
    elif command == "package":
        configuration, mode = args
        package = ROOT / "artifacts" / configuration / PACKAGE_NAME
        stage_package(package, configuration, include_windows=(mode == "dual"))
        print(package)
    elif command == "install":
        install(*(Path(value) for value in args))
    elif command == "scenario":
        game, dependency, mode = args
        stage_scenario(Path(game), Path(dependency), mode)
