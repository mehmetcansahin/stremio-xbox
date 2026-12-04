"""Build a deterministic source ZIP from an exact, reviewed inventory."""

import argparse
from pathlib import Path, PureWindowsPath
import hashlib
import os
import shutil
import tempfile
from zipfile import ZIP_DEFLATED, ZipFile, ZipInfo


ROOT = Path(__file__).resolve().parents[1]
PUBLIC_FIXTURES = {
    f"artifacts/qa-fixtures/multitrack/{file}"
    for file in ("mkv-smoke.mkv", "multitrack.mp4", "README.md", "subtitles.srt")
}


def build(source: Path, inventory: Path, output: Path) -> str:
    names = inventory.read_text(encoding="utf-8").splitlines()
    if not names or len(names) != len(set(name.casefold() for name in names)):
        raise ValueError("Empty inventory or duplicate ZIP member")

    # Never overwrite the last usable release if an input is missing, a read
    # fails, or the archive cannot be closed. Only exact listed files enter it.
    output.parent.mkdir(parents=True, exist_ok=True)
    fd, temp_name = tempfile.mkstemp(prefix=output.name + ".", dir=output.parent)
    os.close(fd)
    temp = Path(temp_name)
    try:
        with ZipFile(temp, "w") as archive:
            for name in sorted(names):
                parts = name.split("/")
                if (PureWindowsPath(name).drive or "\\" in name or ":" in name
                        or any(p.casefold() in ("", ".", "..", ".git") for p in parts)
                        or (parts[0].casefold() == "artifacts" and name not in PUBLIC_FIXTURES)):
                    raise ValueError(f"Invalid inventory path: {name}")
                path = source.joinpath(*parts)
                if path.resolve(strict=True) != path.absolute() or not path.is_file():
                    raise ValueError(f"Not a regular file in the reviewed export: {name}")
                # Stable metadata: no host timestamps, directory entries or user details.
                member = ZipInfo(name)
                member.create_system = 3
                member.external_attr = 0o100644 << 16
                member.compress_type = ZIP_DEFLATED
                with path.open("rb") as src, archive.open(member, "w") as dst:
                    shutil.copyfileobj(src, dst)
        with temp.open("rb") as stream:
            digest = hashlib.file_digest(stream, "sha256").hexdigest()
        os.replace(temp, output)
        return digest
    finally:
        temp.unlink(missing_ok=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("product", choices=("stremio",))
    parser.parse_args()
    inventory = Path(__file__).with_name("stremio-source-files.txt")
    output = ROOT / "artifacts" / "Stremio-source.zip"
    print(f"{build(ROOT, inventory, output)}  {output.name}")
