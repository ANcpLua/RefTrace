"""Run existing tools with argument lists and preserve their exact outputs."""
from __future__ import annotations

import difflib
import json
from pathlib import Path
import subprocess

from .nuget import (AuditError, Cache, assemblies, implementation_assembly, is_commit,
                    release_commit, source_url, try_github_repository, unpack, validate_hash)

# The statuses of a source file that was read; any other status leaves the package's source incomplete.
RETRIEVED = ("retrieved-at-nuspec-commit", "retrieved-at-release-tag")


def run(arguments: list[str], *, timeout: int = 120) -> str:
    result = subprocess.run(arguments, text=True, encoding="utf-8", errors="replace", capture_output=True, timeout=timeout)
    if result.returncode:
        raise AuditError(f"Command failed ({result.returncode}): {arguments[0]}\n{result.stderr[-2000:]}")
    return result.stdout


def ref_json(ref: list[str], arguments: list[str]) -> dict:
    value = json.loads(run([*ref, *arguments, "--json"]))
    if value.get("schemaVersion") != 2 or "data" not in value:
        raise AuditError("Unsupported RefTrace report schema")
    return value["data"]


def package_evidence(package: str, version: str, folder: Path, cache: Cache,
                     ref: list[str], ilspy: str, probes: dict, feed: dict) -> dict:
    key = package.lower()
    base = f'{feed["content"]}{key}/{version.lower()}/{key}.{version.lower()}'
    data = cache.get(base + ".nupkg", immutable=True)
    registration = json.loads(cache.get(f'{feed["registration"]}{key}/{version.lower()}.json'))
    catalog_url = registration["catalogEntry"]
    catalog = json.loads(cache.get(catalog_url, immutable=True))
    if catalog.get("packageHashAlgorithm") != "SHA512":
        raise AuditError("Unsupported package hash algorithm in the NuGet catalog")
    validate_hash(data, catalog["packageHash"].encode())
    archive = folder / "package"
    metadata = unpack(data, archive)
    if metadata["id"].lower() != key:
        raise AuditError("The package ID does not match its requested coordinate")
    metadata["integrity"] = "SHA-512 matches NuGet feed; not a signature or reproducible-build proof"
    metadata["hashSource"] = catalog_url
    metadata["listed"] = registration.get("listed")
    metadata["published"] = registration.get("published")
    metadata["assemblies"] = []
    built_from = None
    for dll in assemblies(archive):
        target = folder / (dll.stem + ".assembly.json")
        evidence = ref_json(ref, ["assembly", str(dll), "--type", "*"])
        target.write_text(json.dumps(evidence, indent=2) + "\n", encoding="utf-8")
        metadata["assemblies"].append({"path": str(dll.relative_to(archive)),
                                      "report": str(target), "targetFramework": evidence.get("targetFramework")})
        if dll.name.lower() == package.lower() + ".dll":
            built_from = assembly_commit(evidence.get("informationalVersion"))
            decompile_target = implementation_assembly(archive, dll.name) or dll
            for type_name in probes.get("types", []):
                text = run([ilspy, "-t", type_name, str(decompile_target)])
                (folder / (type_name + ".cs")).write_text(text, encoding="utf-8")
    metadata.update(collect_source(metadata["repository"], probes, version, built_from, cache, folder))
    if not metadata["assemblies"]:
        metadata["notes"] = ["No supported ref/lib DLL; inspect extracted SDK/build/analyzer assets instead."]
    (folder / "evidence.json").write_text(json.dumps(metadata, indent=2) + "\n", encoding="utf-8")
    return metadata


def assembly_commit(informational_version: str | None) -> str | None:
    """The commit after the '+' of an assembly's informational version, where Source Link writes it."""
    commit = (informational_version or "").partition("+")[2]
    return commit if is_commit(commit) else None


def collect_source(declared: dict, probes: dict, version: str, built_from: str | None,
                   cache: Cache, folder: Path) -> dict:
    """Read the probe's source files at the commit the nupkg declares.

    A package whose nuspec names no GitHub repository commit (such as TraceEvent, or one pointing at an
    internal non-GitHub mirror) is read at the probe's sourceRelease instead: the tag of this version,
    such as v4.0.2, resolved to its commit when the review runs, so a new version needs no new entry.
    The tag says which upstream revision was released, not that the package was built from it, so the
    result also records the commit the main assembly names and whether the two agree."""
    files = probes.get("sourceFiles", [])
    release = probes.get("sourceRelease")
    if not files or not release or (
        is_commit(declared.get("commit")) and try_github_repository(declared.get("url", "")) is not None
    ):
        return {"sourceProvenance": "nupkg repository declaration",
                "source": read_source(declared, files, "retrieved-at-nuspec-commit", cache, folder)}
    tag = release["tag"].replace("{version}", version)
    result = {"sourceProvenance": f'release tag {tag} of {release["url"]}; not declared by the nupkg'}
    try:
        commit = release_commit(cache, release["url"], tag)
    except AuditError as error:
        result["source"] = [{"file": file, "status": "unavailable", "error": str(error)} for file in files]
        return result
    result["sourceRelease"] = {"tag": tag, "commit": commit, "assemblyCommit": built_from,
                               "assemblyCommitMatches": None if built_from is None else built_from.lower() == commit.lower()}
    result["source"] = read_source({"url": release["url"], "commit": commit}, files, "retrieved-at-release-tag",
                                   cache, folder)
    return result


def read_source(repository: dict, files: list[str], status: str, cache: Cache, folder: Path) -> list[dict]:
    source = []
    for index, file in enumerate(files):
        url = source_url(repository, file)
        if url is None:
            source.append({"file": file, "status": "no-immutable-repository-coordinate"})
            continue
        try:
            text = cache.get(url, immutable=True)
            target = folder / f"source-{index}.cs"
            target.write_bytes(text)
            source.append({"file": file, "url": url, "path": str(target), "status": status})
        except AuditError as error:
            source.append({"file": file, "url": url, "status": "unavailable", "error": str(error)})
    return source


def compare(before: Path, after: Path, output: Path) -> list[str]:
    """Compare declared metadata signatures and decompiled text, not compatibility."""
    reports = []
    for name in sorted({p.name for root in (before, after) for p in root.glob("*.cs") if not p.name.startswith("source-")}):
        left, right = before / name, after / name
        old = left.read_text(encoding="utf-8", errors="replace").splitlines(True) if left.exists() else []
        new = right.read_text(encoding="utf-8", errors="replace").splitlines(True) if right.exists() else []
        diff = "".join(difflib.unified_diff(old, new, fromfile=str(left), tofile=str(right)))
        if diff:
            target = output / (name + ".diff")
            target.write_text(diff, encoding="utf-8")
            reports.append(str(target))

    def signatures(path: Path) -> set[str]:
        if not path.exists():
            return set()
        report = json.loads(path.read_text(encoding="utf-8"))
        result = set()
        for entry in report["types"]:
            header = {key: entry.get(key) for key in ("name", "kind", "modifiers", "baseType", "interfaces", "genericParameters",
                                                      "closedDerivedTypes", "unionCases", "layout",
                                                      "experimental", "obsolete", "obsoleteIsError")}
            result.add("type " + json.dumps(header, sort_keys=True, separators=(",", ":")))
            for member in entry["members"]:
                markers = ""
                if member.get("experimental") is not None:
                    exp = member["experimental"]
                    markers += "[experimental] " if exp == "" else f"[experimental {exp}] "
                if member.get("obsolete") is not None:
                    obs = " ".join(member["obsolete"].splitlines())
                    err = " error" if member.get("obsoleteIsError") is True else ""
                    markers += f"[obsolete{err}" + (f": {obs}" if obs else "") + "] "
                result.add(f'{entry["name"]}::{markers}{member["signature"]}')
        return result

    for name in sorted({p.name for root in (before, after) for p in root.glob("*.assembly.json")}):
        old, new = signatures(before / name), signatures(after / name)
        if old == new:
            continue
        target = output / (Path(name).stem + ".api-diff.json")
        target.write_text(json.dumps({"added": sorted(new - old), "removed": sorted(old - new),
            "scope": "declared public/protected metadata signatures; not binary or source compatibility"}, indent=2), encoding="utf-8")
        reports.append(str(target))
    return reports
