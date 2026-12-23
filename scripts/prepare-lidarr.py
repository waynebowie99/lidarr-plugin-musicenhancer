#!/usr/bin/env python3
"""Prepare verified, prebuilt Lidarr references without installing or running Lidarr."""

import hashlib
import platform
import shutil
import sys
import tarfile
import tempfile
import urllib.request
import zipfile
from pathlib import Path, PurePosixPath


# Build each target framework against the oldest supported Lidarr release for
# that framework so the plugin also loads on newer hosts (.NET rolls assembly
# references forward, but not backward): net8.0 -> Lidarr 3.1.6, net10.0 ->
# Lidarr 4.0.0 (Lidarr 4 runs on .NET 10 and only installs net10.0 zips).
# GitHub release asset digests, not checksums fetched alongside the download.
# https://github.com/Lidarr/Lidarr/releases/tag/v3.1.6.5079
# https://github.com/Lidarr/Lidarr/releases/tag/v4.0.0.5292 (prerelease)
RELEASES = [
    {
        "version": "3.1.6.5079",
        "channel": "master",
        "sha256": {
            "linux-core-x64": "fed16c58f5de797be955e830a3a93994f020c1d8d60f5a6cb061d7647d45b8bc",
            "linux-core-arm64": "52cbf5468cc3ee11149891e5a43333ebfd62591989a3226795067736bf93fb97",
            "osx-core-x64": "0ef07a989f24f8362c84289b19d78878e3d898b9ed870e5b17e0d5dbba75f574",
            "osx-core-arm64": "50a866bea62e97a78666b94f53c5b115e508faa415329e7e1e974e9be2ba320f",
            "windows-core-x64": "449a74d839436381d3b1d0bb094b2d807e0309b844a2fbd2a2e82ccc26d05272",
        },
    },
    {
        "version": "4.0.0.5292",
        "channel": "develop",
        "sha256": {
            "linux-core-x64": "6b014ced8c35877473862bec9001fd755b4d24c107153a1e9e9e51d9c4076046",
            "linux-core-arm64": "f1fbbaa218a121055b4a083052486c15b272dca3720fd58b6a221f99a0f7a07d",
            "osx-core-x64": "0e374ccb1a2a095f7499485f2b190509d1d8a6be0e6e95ed2e16c86d13f6c63f",
            "osx-core-arm64": "792f852fc1b9b3665a1bd1583e256d3351db62418392319007da2ee6c420207e",
            "windows-core-x64": "fa2e858e3e86db5af66055493825a14bc52318cf61672d06c9961e01b19226a3",
        },
    },
]
REQUIRED = {
    "Lidarr.Core.dll", "Lidarr.Common.dll", "Lidarr.Http.dll", "Lidarr.Api.V1.dll",
    "NLog.dll", "FluentValidation.dll", "Newtonsoft.Json.dll", "System.IO.Abstractions.dll",
    "TagLibSharp.dll",
}


def verify_archive(archive, expected):
    with archive.open("rb") as stream:
        actual = hashlib.file_digest(stream, "sha256").hexdigest()
    if actual != expected:
        raise ValueError(f"SHA-256 mismatch for {archive.name}: expected {expected}, got {actual}")


def extract_assemblies(archive, destination):
    """Copy only regular DLL files immediately inside Lidarr/, never archive paths."""
    found = set()
    if archive.name.endswith(".zip"):
        with zipfile.ZipFile(archive) as bundle:
            for member in bundle.infolist():
                path = PurePosixPath(member.filename)
                if len(path.parts) != 2 or path.parts[0] != "Lidarr" or path.suffix != ".dll":
                    continue
                if member.is_dir() or path.name in found:
                    raise ValueError(f"Invalid or duplicate assembly member: {member.filename}")
                if member.file_size > 100 * 1024 * 1024:
                    raise ValueError(f"Oversized assembly: {member.filename}")
                with bundle.open(member) as source, (destination / path.name).open("wb") as target:
                    shutil.copyfileobj(source, target)
                found.add(path.name)
    else:
        with tarfile.open(archive, "r:gz") as bundle:
            for member in bundle:
                path = PurePosixPath(member.name)
                if len(path.parts) != 2 or path.parts[0] != "Lidarr" or path.suffix != ".dll":
                    continue
                if not member.isfile() or path.name in found:
                    raise ValueError(f"Invalid or duplicate assembly member: {member.name}")
                if member.size > 100 * 1024 * 1024:
                    raise ValueError(f"Oversized assembly: {member.name}")
                with bundle.extractfile(member) as source, (destination / path.name).open("wb") as target:
                    shutil.copyfileobj(source, target)
                found.add(path.name)
    missing = REQUIRED - found
    if missing:
        raise ValueError(f"Required Lidarr assemblies missing: {', '.join(sorted(missing))}")
    return len(found)


def prepare(release, rid, cache):
    version = release["version"]
    sha256 = release["sha256"][rid]
    suffix = ".zip" if rid.startswith("windows-") else ".tar.gz"
    name = f"Lidarr.{release['channel']}.{version}.{rid}{suffix}"
    archive = cache / name
    if not archive.exists():
        url = f"https://github.com/Lidarr/Lidarr/releases/download/v{version}/{name}"
        print(f"Downloading {url}", flush=True)
        with tempfile.TemporaryDirectory(dir=cache) as temporary:
            download = Path(temporary) / name
            request = urllib.request.Request(url, headers={"User-Agent": "MusicEnhancer-build"})
            with urllib.request.urlopen(request, timeout=60) as response, download.open("wb") as target:
                total = 0
                while chunk := response.read(1024 * 1024):
                    total += len(chunk)
                    if total > 256 * 1024 * 1024:
                        raise ValueError("Lidarr archive exceeds 256 MiB")
                    target.write(chunk)
            verify_archive(download, sha256)
            download.replace(archive)

    # Reverify cached archives and re-extract so edited DLLs cannot become references.
    verify_archive(archive, sha256)
    destination = cache / version
    if destination.is_symlink():
        raise ValueError("Refusing to replace a symlink at the generated reference directory")
    with tempfile.TemporaryDirectory(dir=cache) as temporary:
        staged = Path(temporary) / version
        staged.mkdir()
        count = extract_assemblies(archive, staged)
        if destination.exists():
            shutil.rmtree(destination)
        staged.replace(destination)
    print(f"Prepared {count} verified Lidarr {version} assemblies in {destination}")


def main():
    system = {"Darwin": "osx", "Linux": "linux", "Windows": "windows"}.get(platform.system())
    machine = {"arm64": "arm64", "aarch64": "arm64", "x86_64": "x64", "AMD64": "x64"}.get(platform.machine())
    rid = f"{system}-core-{machine}"
    if any(rid not in release["sha256"] for release in RELEASES):
        raise ValueError("Supported build hosts: Linux, macOS, or Windows, x64 or arm64")

    root = Path(__file__).resolve().parent.parent
    cache = root / "_temp" / "lidarr"
    cache.mkdir(parents=True, exist_ok=True)
    for release in RELEASES:
        prepare(release, rid, cache)


if __name__ == "__main__":
    try:
        main()
    except (OSError, ValueError, tarfile.TarError, zipfile.BadZipFile) as error:
        sys.exit(f"Lidarr preparation failed: {error}")
