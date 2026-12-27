# Copyright 2026 TXH Cat. Licensed under the Apache License, Version 2.0.
"""Export a Unity query profile and analyze project scripts in an isolated workspace."""
import argparse
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile


KINDS = {"EntityId": "number", "Number": "number", "Bool": "boolean", "Vec3": "vector"}
BEGIN = "-- BEGIN LUAUFLOW_QUERIES"
END = "-- END LUAUFLOW_QUERIES"
DEFINITIONS = "luauflow.d.luau"
DIAGNOSTIC = re.compile(r"^(.+)\((\d+),(\d+)\):\s*(.+)$")


def checked(path):
    # resolve also follows directory junctions on Windows. Reject Win32 aliases
    # before creating a new destination where resolve cannot normalize them.
    if (not path.is_absolute() or path.resolve() != path or path.is_symlink() or
            any(part.endswith((" ", ".")) or ":" in part or "\\" in part for part in path.parts[1:]) or
            (path.is_file() and path.stat().st_nlink != 1)):
        raise ValueError(f"Unsafe or linked path: {path}")
    return path


def relative(root, path):
    try:
        return Path(os.path.relpath(path, root)).as_posix()
    except ValueError:  # A package on another Windows volume.
        return path.as_posix()


def query_types(template, catalog, *, deterministic=False):
    if template.count(BEGIN) != 1 or template.count(END) != 1 or template.index(BEGIN) >= template.index(END):
        raise ValueError("Invalid query markers in the installed SDK type template")
    if not isinstance(catalog, dict) or not isinstance(catalog.get("queries"), list):
        raise ValueError("Expected a queries array in the project catalog")
    queries = {}
    seen = set()
    for entry in catalog["queries"]:
        name = entry.get("name") if isinstance(entry, dict) else None
        if not isinstance(name, str) or not name or "\0" in name or name in seen:
            raise ValueError(f"Invalid or duplicate query name: {name!r}")
        args, result = entry.get("args"), entry.get("result")
        if (not isinstance(args, list) or len(args) > 16 or
                not all(isinstance(kind, str) and kind in KINDS for kind in [*args, result]) or
                not isinstance(entry.get("nullable"), bool) or not isinstance(entry.get("deterministicAllowed"), bool)):
            raise ValueError(f"Invalid signature for query {name!r}")
        seen.add(name)
        if deterministic and not entry["deterministicAllowed"]:
            continue
        # Query names are arbitrary UTF-8 keys. Preserve punctuation, reserved
        # words and Unicode while keeping the declaration on one physical line.
        key = "".join(f"\\{ord(c):03d}" if ord(c) < 32 else "\\" + c if c in '"\\' else c for c in name)
        arguments = ", ".join(KINDS[kind] for kind in args)
        returns = KINDS[result] + ("?" if entry["nullable"] else "")
        policy = "deterministic" if entry["deterministicAllowed"] else "host only"
        queries[name] = f'    ["{key}"]: ({arguments}) -> {returns}, -- {policy}'
    lines = ["type LuauFlowQueries = {", *(queries[key] for key in sorted(queries)), "}"]
    return template.partition(BEGIN)[0] + "\n".join(lines) + template.partition(END)[2]


def config(aliases):
    return json.dumps({"languageMode": "strict", "aliases": aliases}, indent=2, ensure_ascii=False) + "\n"


def publish(path, data):
    if path.is_file() and path.read_bytes() == data:
        return
    path.parent.mkdir(parents=True, exist_ok=True)
    temp = tempfile.NamedTemporaryFile(dir=path.parent, delete=False)
    staged = Path(temp.name)
    try:
        with temp:
            temp.write(data)
        checked(path)
        staged.replace(path)
    finally:
        staged.unlink(missing_ok=True)


def sources(root):
    def fail(error):
        raise error

    for parent, folders, files in os.walk(root, onerror=fail):
        for name in folders:
            checked(Path(parent, name))
        for name in sorted(files):
            path = Path(parent, name)
            if path.suffix in (".luau", ".lua"):
                if not checked(path).is_file():
                    raise ValueError(f"Expected a regular script: {path}")
                yield path


def diagnostics(output, work, originals):
    # luau-lsp writes startup messages and multiline type errors to stderr.
    # A continuation belongs to its preceding diagnostic, not another file.
    report = []
    errors = warnings = 0
    for line in output.splitlines():
        if not line.strip() or line.startswith("[INFO]"):
            continue
        match = DIAGNOSTIC.match(line)
        if match:
            name, row, column, text = match.groups()
            original = originals.get(work / name)
            if not original:
                raise ValueError("luau-lsp reported a diagnostic outside the script snapshot")
            if text.partition(":")[0].endswith("Error"):
                errors += 1
            else:
                warnings += 1
                text = "Warning: " + text
            report.append(f"{original}({row},{column}): {text}")
        elif report:
            report[-1] += " " + line.strip()
        else:
            report.append(line)
    for line in report:
        for prefix in (str(work), work.as_posix()):
            line = re.sub(re.escape(prefix) + r"[/\\]?", "", line, flags=re.IGNORECASE)
        print(line, file=sys.stderr)
    return errors, warnings


def analyze(executable, project, package, roots, definition, data):
    binary = shutil.which(executable)
    if not binary:
        raise ValueError(f"Cannot find luau-lsp: {executable}")
    # Keeping the workspace outside the project also prevents inheritance of
    # the project's .luaurc, which luau-lsp searches for in ancestor folders.
    parent = Path(tempfile.gettempdir()).resolve()
    if parent.is_relative_to(project) or parent.is_relative_to(package):
        raise ValueError("Use a system temporary directory outside the Unity project and Core package")
    with tempfile.TemporaryDirectory(prefix="luauflow-analysis-", dir=parent) as scratch:
        work = Path(scratch).resolve()
        aliases = {"game": "Game", "luauflow": "LuauFlow", "luauflow-gen": "Generated"}
        (work / ".luaurc").write_bytes(config(aliases).encode("utf8"))
        (work / DEFINITIONS).write_bytes(data)
        originals = {work / DEFINITIONS: relative(project, definition)}
        for alias, root in roots.items():
            for file in sources(root):
                dst = work / aliases[alias] / file.relative_to(root)
                dst.parent.mkdir(parents=True, exist_ok=True)
                shutil.copyfile(file, dst)
                originals[dst] = relative(project, file)
        if not (work / "Game").is_dir():
            raise ValueError(f"No Luau scripts in {relative(project, roots['game'])}")
        command = [str(Path(binary).absolute()), "analyze", "--platform=standard",
                   "--definitions=@luauflow=" + DEFINITIONS, "Game"]
        result = subprocess.run(command, cwd=work, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                                encoding="utf8", errors="replace", timeout=100)
        errors, warnings = diagnostics(result.stdout, work, originals)
        if result.returncode or errors:
            print(f"LF_LUAU_ANALYZE_FAILED errors={max(1, errors)} warnings={warnings} exit={result.returncode}")
            return 1
    print(f"LF_LUAU_ANALYZE_OK errors=0 warnings={warnings}")
    return 0


def run(args):
    profile = args.profile
    if (not re.fullmatch(r"[A-Za-z0-9_-]{1,64}", profile) or
            re.fullmatch(r"(?i)(?:con|prn|aux|nul|com\d|lpt\d)", profile)):
        raise ValueError("Expected a safe ASCII profile name")
    project, package = checked(args.project), checked(args.package)
    if not project.is_dir() or not package.is_dir():
        raise ValueError("Expected an existing Unity project and installed Core package")
    if (args.scripts.anchor or not args.scripts.parts or
            args.scripts.parts[0].casefold() in {"packages", "library"}):
        raise ValueError("--scripts must be a project-relative scripts root outside Packages and Library")
    game = checked(project / args.scripts / "Game")
    root = checked(project / "Library/LuauFlow/Types" / profile)
    if root.is_relative_to(package) or package.is_relative_to(root):
        raise ValueError("Type output overlaps the installed package")
    definition, luaurc = checked(root / DEFINITIONS), checked(root / ".luaurc")
    catalog = checked(project / args.catalog)
    if catalog in (definition, luaurc) or any(p.exists() and not p.is_file() for p in (definition, luaurc)):
        raise ValueError("Invalid or overlapping type output paths")
    roots = {"game": game, "luauflow": checked(package / "Scripts~/LuauFlow"),
             "luauflow-gen": checked(package / "Scripts~/Generated")}
    template = checked(package / "Tools~/Types" / DEFINITIONS).read_text("utf8")
    signatures = json.loads(catalog.read_text("utf-8-sig"))
    data = query_types(template, signatures, deterministic=args.deterministic).encode("utf8")
    declared = sum(1 for entry in signatures["queries"] if not args.deterministic or entry["deterministicAllowed"])
    ide = config({alias: relative(project, source) for alias, source in roots.items()})
    publish(definition, data)
    publish(luaurc, ide.encode("utf8"))
    print(f"LF_TYPES_EXPORTED {relative(project, definition)} {relative(project, luaurc)}")
    print(f"LF_QUERY_COVERAGE declared={declared} dynamic=untyped "
          "Only declared queries are checked. Use (LF.query :: any) for dynamic lookup.")
    return 0 if args.export_only else analyze(args.lsp, project, package, roots, definition, data)


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--project", required=True, type=Path)
    parser.add_argument("--scripts", required=True, type=Path, help="Project-relative root containing Game")
    parser.add_argument("--package", required=True, type=Path, help="Absolute com.luauflow.core path")
    parser.add_argument("--profile", required=True)
    parser.add_argument("--catalog", required=True, type=Path)
    parser.add_argument("--lsp", help="Path to luau-lsp")
    parser.add_argument("--export-only", action="store_true")
    parser.add_argument("--deterministic", action="store_true", help="Exclude host-only queries from the type environment")
    args = parser.parse_args(argv)
    if not args.export_only and not args.lsp:
        parser.error("Analysis requires --lsp")
    try:
        return run(args)
    except (OSError, ValueError, subprocess.TimeoutExpired) as error:
        print(f"LuauFlow analysis error: {error}", file=sys.stderr)
        return 2


if __name__ == "__main__":
    raise SystemExit(main())
