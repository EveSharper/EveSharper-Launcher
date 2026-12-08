"""Bundle portable PostgreSQL and .NET runtimes for the Windows launcher."""
import argparse
import hashlib
import tarfile
from pathlib import Path, PurePosixPath
from zipfile import ZipFile, ZIP_DEFLATED


def build(dotnet, postgres, output):
    with postgres.open("rb") as stream:
        if hashlib.file_digest(stream, "sha256").hexdigest() != "bebadbe868ed53adb1c12033a381e41005915205ea9fedaa2349f5467fa7016b":
            raise ValueError("Unexpected PostgreSQL distribution")
    with ZipFile(output, "x", ZIP_DEFLATED, compresslevel=5) as bundle:
        for item in ["dotnet.exe", "LICENSE.txt", "ThirdPartyNotices.txt", "host/fxr", "shared/Microsoft.NETCore.App", "shared/Microsoft.AspNetCore.App"]:
            path = dotnet / item
            paths = [path] if path.is_file() else sorted(path.rglob("*"))
            if not paths:
                raise ValueError(f"Missing runtime component {item}")
            for file in paths:
                if file.is_file():
                    bundle.write(file, "dotnet/" + file.relative_to(dotnet).as_posix())
        with ZipFile(postgres) as jar, jar.open("postgres-windows-x86_64.txz") as packed, tarfile.open(fileobj=packed, mode="r|xz") as files:
            for entry in files:
                path = PurePosixPath(entry.name)
                if path.is_absolute() or ".." in path.parts or "\\" in entry.name or ":" in entry.name:
                    raise ValueError("Unexpected PostgreSQL archive path")
                if entry.isdir():
                    continue
                if not entry.isfile():
                    raise ValueError(f"Unexpected member {entry.name}")
                bundle.writestr("postgres/" + str(path), files.extractfile(entry).read())


if __name__ == "__main__":
    cli = argparse.ArgumentParser(description=__doc__)
    for arg in ("dotnet", "postgres", "output"):
        cli.add_argument(arg, type=Path)
    args = cli.parse_args()
    build(args.dotnet, args.postgres, args.output)
