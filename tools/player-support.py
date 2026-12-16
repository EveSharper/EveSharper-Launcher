"""Bundle the .NET runtime that runs Sharper's tools (start-client, configure-client, build-static-cache) on Windows."""
import argparse
from pathlib import Path
from zipfile import ZipFile, ZIP_DEFLATED


def build(dotnet, output):
    with ZipFile(output, "x", ZIP_DEFLATED, compresslevel=5) as bundle:
        for item in ["dotnet.exe", "LICENSE.txt", "ThirdPartyNotices.txt", "host/fxr", "shared/Microsoft.NETCore.App", "shared/Microsoft.AspNetCore.App"]:
            path = dotnet / item
            paths = [path] if path.is_file() else sorted(path.rglob("*"))
            if not paths:
                raise ValueError(f"Missing runtime component {item}")
            for file in paths:
                if file.is_file():
                    bundle.write(file, "dotnet/" + file.relative_to(dotnet).as_posix())


if __name__ == "__main__":
    cli = argparse.ArgumentParser(description=__doc__)
    for arg in ("dotnet", "output"):
        cli.add_argument(arg, type=Path)
    args = cli.parse_args()
    build(args.dotnet, args.output)
