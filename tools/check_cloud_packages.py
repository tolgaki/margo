#!/usr/bin/env python3
"""Check the dependency graph of the packed Margo Cloud NuGet packages.

Standard library only; reads the .nupkg files in one folder (what `dotnet pack -o` wrote) and makes no network call.

    python3 tools/check_cloud_packages.py DIR

It checks what a consumer such as Alex actually restores, from each package's .nuspec:

- exactly the expected packages were packed, each once and at one version;
- every Margo.Cloud dependency is one of those packages, at that same version (a project reference to a project that
  is not packed would make the package unrestorable);
- no host-neutral package depends, directly or through other Margo.Cloud packages, on the registration packages
  (Hosting, Auth), and none of them depends directly on Agent 365, Entra sign-in or Azure management packages.

Third-party packages' own dependencies are not resolved here (that needs the feed). The one known such edge is
Azure.Identity (managed identity for Blob Storage and Voice Live), which brings Microsoft.Identity.Client; it signs the
service in to Azure, never a person.
"""

from __future__ import annotations

import sys
import xml.etree.ElementTree as ET
import zipfile
from pathlib import Path

CORE = {
    "Margo.Cloud.State.Core", "Margo.Cloud.State.Work", "Margo.Cloud.Core", "Margo.Cloud.WorkIQ", "Margo.Cloud.Guard",
    "Margo.Cloud.Engine", "Margo.Cloud.Orchestrator", "Margo.Cloud.Orchestrator.Azure", "Margo.Cloud.Voice",
}
REGISTRATION = {"Margo.Cloud.Hosting", "Margo.Cloud.Auth"}
FORBIDDEN_PREFIXES = ("Microsoft.Agents.", "Microsoft.Identity.", "Microsoft.IdentityModel.", "Azure.ResourceManager")


def read(nupkg: Path) -> tuple[str, str, set[str], dict[str, str]]:
    with zipfile.ZipFile(nupkg) as archive:
        name = next(n for n in archive.namelist() if n.endswith(".nuspec") and "/" not in n)
        root = ET.fromstring(archive.read(name))
    ns = {"n": root.tag.split("}")[0].strip("{")}
    meta = root.find("n:metadata", ns)
    package_id = meta.findtext("n:id", namespaces=ns)
    version = meta.findtext("n:version", namespaces=ns)
    deps = {d.get("id"): d.get("version") for d in meta.iterfind(".//n:dependency", ns)}
    return package_id, version, set(deps), deps


def check(folder: Path) -> list[str]:
    problems: list[str] = []
    packages: dict[str, dict[str, str]] = {}
    versions: set[str] = set()
    for nupkg in sorted(folder.glob("*.nupkg")):
        package_id, version, _, deps = read(nupkg)
        if package_id in packages:
            problems.append(f"{package_id} was packed more than once")
        packages[package_id] = deps
        versions.add(version)

    expected = CORE | REGISTRATION
    if set(packages) != expected:
        problems.append(f"packed {sorted(packages)}, expected {sorted(expected)}")
    if len(versions) != 1:
        problems.append(f"packages have different versions: {sorted(versions)}")
    version = next(iter(versions), "")

    for package_id, deps in packages.items():
        for dep, dep_version in deps.items():
            if dep.startswith("Margo.Cloud.") and dep not in expected:
                problems.append(f"{package_id} depends on {dep}, which is not a published package")
            elif dep.startswith("Margo.Cloud.") and dep_version != version:
                problems.append(f"{package_id} depends on {dep} {dep_version}, not {version}")
            if package_id in CORE and dep.startswith(FORBIDDEN_PREFIXES):
                problems.append(f"{package_id} depends on {dep} (sign-in or management, not host-neutral)")

    for package_id in sorted(CORE & set(packages)):
        seen: set[str] = set()
        pending = [package_id]
        while pending:
            for dep in packages.get(pending.pop(), {}):
                if dep.startswith("Margo.Cloud.") and dep not in seen:
                    seen.add(dep)
                    pending.append(dep)
        if reached := sorted(seen & REGISTRATION):
            problems.append(f"{package_id} reaches the registration packages {reached}")

    return problems


def main(argv: list[str]) -> int:
    if len(argv) != 2 or not Path(argv[1]).is_dir():
        print("usage: check_cloud_packages.py DIR", file=sys.stderr)
        return 2
    problems = check(Path(argv[1]))
    for problem in problems:
        print("error: " + problem, file=sys.stderr)
    if not problems:
        print("ok: the packed dependency graph is host-neutral")
    return 1 if problems else 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
