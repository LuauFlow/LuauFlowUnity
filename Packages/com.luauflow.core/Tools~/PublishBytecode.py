# Copyright 2026 TXH Cat. Licensed under the Apache License, Version 2.0.
"""Check and compile Unity script profiles, then publish the complete set together."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile
from uuid import uuid4

sys.dont_write_bytecode = True
if __package__:
    from .AnalyzeLuau import checked
else:
    from AnalyzeLuau import checked


PROFILES = ("ordinary", "deterministic")
COMPILER = "win-x64/LuauFlowCompiler.exe" if os.name == "nt" else "linux-x64/LuauFlowCompiler"
OWNERSHIP = ".luauflow-managed.json"
GENERATED = (".buffer.gen.cs", ".buffer.gen.luau", "_manifest.gen.luau")


def digest(data):
    return hashlib.sha256(data).hexdigest()


def encode(value):
    return (json.dumps(value, indent=2) + "\n").encode("utf8")


def project_path(project, value):
    if (value.anchor or not value.parts or ".." in value.parts or
            value.parts[0].casefold() in {"library", "packages"}):
        raise ValueError(f"Expected a project-relative directory outside Library and Packages: {value}")
    path = checked(project / value)
    if path.exists() and not path.is_dir():
        raise ValueError(f"Expected a directory: {path}")
    return path


def files(root):
    """Walk physical directories only. Do not silently ignore unreadable entries."""
    if not checked(root).exists():
        return
    if not root.is_dir():
        raise ValueError(f"Expected a directory: {root}")
    names = set()
    for path in sorted(root.iterdir()):
        checked(path)
        key = path.name.casefold()
        if key in names:
            raise ValueError(f"Duplicate path ignoring case: {path}")
        names.add(key)
        if path.is_dir():
            yield from files(path)
        elif path.is_file():
            yield path
        else:
            raise ValueError(f"Expected a regular file: {path}")


def identity(tools, compiler):
    data = json.loads(checked(tools / "manifest.json").read_bytes())
    if (not isinstance(data, dict) or data.get("version") != 1 or
            not isinstance(data.get("files"), list) or not data.get("sdkRevision") or
            not re.fullmatch("[a-f0-9]{40}", data.get("luauCommit", "")) or not data.get("lspVersion")):
        raise ValueError("Invalid SDK tool manifest")
    expected = [item.get("sha256") for item in data["files"] if item.get("path") == COMPILER]
    actual = digest(checked(compiler).read_bytes())
    if expected != [actual]:
        raise ValueError(f"Missing or mismatched SDK compiler for {COMPILER}: {compiler}")
    return dict(version=1, sdkRevision=data["sdkRevision"], luauCommit=data["luauCommit"],
                compilerSha256=actual), data["lspVersion"]


def collect(args, profiles):
    # Use the same private copies for generator checks, analysis and both compilers.
    # Keep project-relative paths so diagnostics can be mapped back to the caller.
    project, package = args.project, args.package
    inputs = {}
    modules = {}
    for root, pattern in ((args.protocols, (".buffer.yaml",)), (args.csharp_root, GENERATED)):
        for file in files(project_path(project, root)):
            if file.name.casefold().endswith(pattern):
                inputs[Path("project") / file.relative_to(project)] = file.read_bytes()
    tools = package / "Tools~"
    for file in files(tools / "Protocols"):
        if file.name.casefold().endswith(".buffer.yaml"):
            inputs[Path("package") / file.relative_to(package)] = file.read_bytes()
    template = Path("Tools~/Types/luauflow.d.luau")
    inputs["package" / template] = checked(package / template).read_bytes()

    def scripts(root, mirror, alias):
        result = {}
        for file in files(root):
            name = file.name.casefold()
            if not name.endswith((".luau", ".lua")):
                if name.endswith(GENERATED):
                    inputs[mirror / file.relative_to(root)] = file.read_bytes()
                continue
            if not file.name.endswith(".luau"):
                raise ValueError(f"Only .luau scripts are supported: {file}")
            relative = file.relative_to(root)
            inputs[mirror / relative] = file.read_bytes()
            if name.endswith(".d.luau"):
                continue
            if any(not re.fullmatch(r"[a-zA-Z0-9_.-]+", part) or part.endswith(".") or
                   re.fullmatch(r"(?i)(con|prn|aux|nul|com\d|lpt\d)(\..*)?", part)
                   for part in relative.with_suffix("").parts):
                raise ValueError(f"Invalid Runtime module path: {file}")
            result[f"@{alias}/{relative.as_posix()}c"] = mirror / relative
        if not result:
            raise ValueError(f"No executable Luau scripts in {root}")
        return result

    common = {}
    for folder, alias in (("LuauFlow", "luauflow"), ("Generated", "luauflow-gen")):
        root = Path("Scripts~") / folder
        common.update(scripts(package / root, "package" / root, alias))
    for profile, (root, catalog) in profiles.items():
        game = project_path(project, root) / "Game"
        modules[profile] = common | scripts(game, Path("project") / root / "Game", "game")
        inputs[Path(profile + ".json")] = checked(catalog).read_bytes()
    return inputs, modules


def invoke(command, mirror, args):
    process = subprocess.run(command, stdin=subprocess.DEVNULL, capture_output=True,
                             encoding="utf8", errors="replace", timeout=120)

    def remap(text):
        for name, original in (("project", args.project), ("package", args.package)):
            text = text.replace(str(mirror / name), str(original))
            text = text.replace((mirror / name).as_posix(), original.as_posix())
        return text

    if process.stderr:
        print(remap(process.stderr), file=sys.stderr, end="")
    if process.returncode:
        if process.stdout:
            print(remap(process.stdout), file=sys.stderr, end="")
        raise ValueError(f"{command[0]} failed with exit code {process.returncode}")
    return remap(process.stdout)


def validate(args, mirror, profiles, inputs):
    project, package = mirror / "project", mirror / "package"
    tools = args.package / "Tools~"
    python = [sys.executable, "-B", "-X", "utf8"]
    for profile, (root, _) in profiles.items():
        generated = root / "Game/Generated"
        if any((path.is_relative_to(Path("project") / args.protocols) and
                path.name.casefold().endswith(".buffer.yaml")) or
               (path.is_relative_to(Path("project") / args.csharp_root) or
                path.is_relative_to(Path("project") / generated)) and path.name.casefold().endswith(GENERATED)
               for path in inputs):
            (project / args.protocols).mkdir(parents=True, exist_ok=True)
            invoke([*python, checked(tools / "LuauFlowBufferGen.py"), "--unity-project", project,
                    "--scan", args.protocols, "--import-root", package / "Tools~/Protocols",
                    "--luau-out", generated, "--csharp-out", args.csharp_root, "--check"], mirror, args)
        report = invoke([*python, checked(tools / "AnalyzeLuau.py"), "--project", project,
                         "--package", package, "--profile", "Release-" + profile,
                         "--scripts", root, "--catalog", mirror / (profile + ".json"), "--lsp", args.lsp,
                         *(["--deterministic"] if profile == "deterministic" else [])],
                        mirror, args)
        if "LF_LUAU_ANALYZE_OK" not in report:
            raise ValueError(f"Missing analysis result for {profile}")
        # Type exports here are private to the temporary compilation snapshot.
        for line in report.splitlines():
            if not line.startswith("LF_TYPES_EXPORTED "):
                print(line)


def compile_profile(args, mirror, target, profile, sdk, scripts):
    deterministic = profile == "deterministic"
    opt = 0 if deterministic else 2
    modules = []
    for path, relative in sorted(scripts.items()):
        output = target / path[1:]
        output.parent.mkdir(parents=True, exist_ok=True)
        command = [args.compiler, "--input", mirror / relative, "--output", output,
                   "--opt", str(opt), "--debug", "1"]
        if deterministic:
            command.extend(["--deterministic", "--virtual-path", path[:-1]])
        try:
            report = invoke(command, mirror, args)
            data = checked(output).read_bytes()
        except (OSError, ValueError) as error:
            raise ValueError(f"Compilation failed for {profile} {path[:-1]}: {error}") from error
        sha256 = digest(data)
        if not data or (deterministic and report.strip() != sha256):
            raise ValueError(f"Invalid compiler output or SHA-256 for {path}")
        modules.append(dict(path=path, size=len(data), sha256=sha256))
    manifest = dict(sdk, profile=profile, optimization=opt, debugLevel=1, modules=modules)
    (target / "manifest.json").write_bytes(encode(manifest))
    if deterministic:
        text = "".join(f"{m['path']}\t{m['sha256']}\n" for m in modules)
        (target / "luauflow-gen/deterministic_verified.manifest").write_bytes(text.encode("utf8"))


def inventory(root):
    return {file.relative_to(root).as_posix(): digest(file.read_bytes()) for file in files(root)
            if file != root / OWNERSHIP}


def owned(root):
    if not checked(root).exists():
        return None
    index = checked(root / OWNERSHIP)
    if not index.is_file() or index.read_bytes() != encode(inventory(root)):
        raise ValueError(f"Refusing to replace an unowned or modified bytecode directory: {root}")
    return index.read_bytes()


def install(staged, output, previous):
    (staged / OWNERSHIP).write_bytes(encode(inventory(staged)))
    if owned(output) != previous:
        raise ValueError(f"Bytecode directory changed during publication: {output}")
    if previous is None:
        staged.rename(output)
        return
    # Keep the old tree outside the scratch directory until the new rename
    # commits. If rollback itself fails, never let scratch cleanup erase it.
    backup = checked(output.parent / (".bytecode-backup-" + uuid4().hex))
    output.rename(backup)
    try:
        if owned(backup) != previous:
            raise ValueError(f"Bytecode directory changed during publication: {output}")
        staged.rename(output)
    except BaseException:
        backup.rename(output)
        raise
    try:
        shutil.rmtree(checked(backup))
    except OSError as error:
        print(f"Could not remove previous bytecode backup {backup}: {error}", file=sys.stderr)


def run(args):
    project, package = checked(args.project), checked(args.package)
    if not project.is_dir() or not package.is_dir():
        raise ValueError("Expected an existing Unity project and installed Core package")
    profiles = {}
    for profile in PROFILES:
        root, catalog = getattr(args, profile + "_root"), getattr(args, profile + "_catalog")
        if (root is None) != (catalog is None):
            raise ValueError(f"Supply both --{profile}-root and --{profile}-catalog")
        if root is not None:
            profiles[profile] = (root, catalog)
    if not profiles:
        raise ValueError("Select at least one bytecode profile")
    output = checked(project / "Library/LuauFlow/Bytecode")
    if (output.is_relative_to(package) or any(p.is_relative_to(output) for p in
            (package, args.compiler, args.lsp, *(catalog for _, catalog in profiles.values())))):
        raise ValueError("Bytecode output overlaps an input path")
    previous = owned(output)
    sdk, version = identity(package / "Tools~", args.compiler)
    checked(args.lsp)
    inputs, modules = collect(args, profiles)
    output.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(prefix=".bytecode-", dir=output.parent) as scratch:
        mirror = checked(Path(scratch))
        if invoke([args.lsp, "--version"], mirror, args).strip() != version:
            raise ValueError(f"Expected luau-lsp {version}")
        for relative, data in inputs.items():
            file = mirror / relative
            file.parent.mkdir(parents=True, exist_ok=True)
            file.write_bytes(data)
        validate(args, mirror, profiles, inputs)
        staged = mirror / "Bytecode"
        for profile, scripts in modules.items():
            compile_profile(args, mirror, staged / profile, profile, sdk, scripts)
        if (identity(package / "Tools~", args.compiler) != (sdk, version) or
                collect(args, profiles) != (inputs, modules) or
                any(checked(mirror / key).read_bytes() != data for key, data in inputs.items())):
            raise ValueError("Inputs changed during bytecode publication")
        install(staged, output, previous)
    print("LF_BYTECODE_STAGED")


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ("project", "package", "compiler", "lsp", "protocols", "csharp-root"):
        parser.add_argument("--" + name, required=True, type=Path)
    for name in PROFILES:
        parser.add_argument("--" + name + "-root", type=Path)
        parser.add_argument("--" + name + "-catalog", type=Path)
    args = parser.parse_args(argv)
    try:
        run(args)
        return 0
    except (OSError, ValueError, subprocess.TimeoutExpired) as error:
        print(f"LuauFlow bytecode error: {error}", file=sys.stderr)
        return 2


if __name__ == "__main__":
    raise SystemExit(main())
