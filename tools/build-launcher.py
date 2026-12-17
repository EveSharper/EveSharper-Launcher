"""Build and check the standalone Windows player download from a source checkout."""
import argparse
import hashlib
import http.client
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile
import time
import urllib.request
from zipfile import ZipFile


ROOT = Path(__file__).resolve().parents[1]
RUNTIME = "https://builds.dotnet.microsoft.com/dotnet"
RUNTIME_FILES = (
    (f"{RUNTIME}/Runtime/10.0.14/dotnet-runtime-10.0.14-win-x64.zip",
     "a176095f1db69b42c81acc60940744078d6bf2d2ac643e418342aa9c81889f4bd13e42f4621b131f9e77e4bc781ad46e375956219df9a4f979031d2a5a8d93cd"),
    (f"{RUNTIME}/aspnetcore/Runtime/10.0.14/aspnetcore-runtime-10.0.14-win-x64.zip",
     "f26712cbc7a0c3de6c78c78d2ec80f5a96e3da97f3ce67e964a66bc2d8638cf02f67113c28be5431b2739b29732d918bc3210064b52c845fe914e56fcd058acb"),
)
EXE = "EveSharper.Launcher.exe"


def fetch(url, path, attempts=2, wait=15):
    """Downloads url to path; a failed try (a read timeout, a dropped connection) is tried once more after a pause."""
    for attempt in range(1, attempts + 1):
        try:
            with urllib.request.urlopen(url, timeout=90) as response, path.open("wb") as file:
                shutil.copyfileobj(response, file, 1024 * 1024)
            return
        except (OSError, http.client.HTTPException) as error:
            if attempt == attempts:
                raise
            print(f"Fetching {url} failed ({error}); trying again in {wait} s.", file=sys.stderr)
            time.sleep(wait)


def run(*args, cwd=ROOT, timeout=None):
    subprocess.run(args, cwd=cwd, check=True, timeout=timeout)


def build(output, version):
    if os.name != "nt":
        raise SystemExit("Use a Windows x64 build machine to run the published executable.")
    if not re.fullmatch(r"(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)", version):
        raise SystemExit("Expected a three-part launcher version.")
    if output.exists():
        raise SystemExit(f"Choose a new output directory: {output}")
    with tempfile.TemporaryDirectory(prefix="EveSharper-build-") as directory:
        work = Path(directory)
        run("dotnet", "run", "--project", "checks/Launcher.Checks.csproj", "-c", "Release")
        run(sys.executable, "tools/client_chunks_test.py")
        for url, expected in RUNTIME_FILES:
            archive = work / url.rsplit("/", 1)[1]
            fetch(url, archive)
            with archive.open("rb") as file:
                if hashlib.file_digest(file, "sha512").hexdigest() != expected:
                    raise ValueError(f"Microsoft runtime checksum mismatch for {archive.name}")
            with ZipFile(archive) as package:
                package.extractall(work / "runtime")
        support = work / "player-support.zip"
        run(sys.executable, ROOT / "tools/player-support.py", work / "runtime", support)
        run("dotnet", "publish", "App/EveSharper.Launcher.csproj", "-c", "Release", "-r", "win-x64",
            "--self-contained", "true", "-o", work / "publish", "-p:PublishSingleFile=true",
            "-p:IncludeNativeLibrariesForSelfExtract=true", "-p:EnableCompressionInSingleFile=true",
            "-p:RuntimeFrameworkVersion=8.0.34", "-p:DebugType=None", "-p:DebugSymbols=false",
            f"-p:Version={version}", f"-p:PlayerSupportZip={support}")
        standalone = work / "standalone"
        standalone.mkdir()
        exe = standalone / EXE
        shutil.copyfile(work / "publish" / EXE, exe)
        run(exe, "--verify-bundle", cwd=standalone, timeout=120)
        with exe.open("rb") as file:
            digest = hashlib.file_digest(file, "sha256").hexdigest()
        output.mkdir(parents=True)
        shutil.copyfile(exe, output / EXE)
        (output / (EXE + ".sha256")).write_text(f"{digest}  {EXE}\n", encoding="ascii", newline="\n")
        print(f"Verified {output / EXE} ({digest})")


if __name__ == "__main__":
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("--version", default="0.1.0")
    cli.add_argument("--output", type=Path, default=ROOT / "artifacts/download")
    options = cli.parse_args()
    build(options.output.resolve(), options.version)
