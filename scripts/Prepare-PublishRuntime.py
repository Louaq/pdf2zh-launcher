"""Remove disposable files from the runtime archive staged for release."""

import argparse
import ast
from copy import copy
import gzip
import hashlib
import io
import json
from pathlib import Path
import posixpath
import re
import tarfile
import uuid


UNPACK_SCRIPT = "Scripts/conda-unpack-script.py"
CACHE = re.compile(r"(.+)/__pycache__/(.+)\.cpython-\d+(?:\.opt-\d+)?\.pyc")


def sha256(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def filtered_unpack_script(script, removed):
    assignment, = [
        statement
        for statement in ast.parse(script).body
        if isinstance(statement, ast.Assign)
        and any(isinstance(target, ast.Name) and target.id == "_prefix_records"
                for target in statement.targets)
    ]
    records = ast.literal_eval(assignment.value)
    lines = script.splitlines(keepends=True)
    kept = [record for record in records if record[0].replace("\\", "/") not in removed]
    lines[assignment.lineno - 1:assignment.end_lineno] = [
        "_prefix_records = [\n",
        *(f"    {record!r},\n" for record in kept),
        "]\n",
    ]
    return "".join(lines).encode("utf-8")


def slim_archive(source, destination):
    with tarfile.open(source, "r:gz") as original:
        members = original.getmembers()
        files = {member.name for member in members if member.isfile()}
        if UNPACK_SCRIPT not in files:
            raise ValueError(f"Runtime archive is missing {UNPACK_SCRIPT}")
        linked_files = {
            posixpath.normpath(posixpath.join(posixpath.dirname(member.name), member.linkname))
            if member.issym() else posixpath.normpath(member.linkname)
            for member in members
            if member.issym() or member.islnk()
        }
        removed = set()
        for name in files - linked_files:
            cache = CACHE.fullmatch(name)
            if cache and f"{cache[1]}/{cache[2]}.py" in files:
                removed.add(name)
            elif name.startswith("Lib/site-packages/gradio/") and name.endswith(".js.map"):
                removed.add(name)
            elif name.startswith("Lib/site-packages/~ymupdf/"):
                removed.add(name)

    # Reopen the source so both passes read the gzip stream sequentially.
    # Keep the runtime hash stable across releases of the same input archive.
    with (
        tarfile.open(source, "r|gz") as original,
        destination.open("xb") as output,
        gzip.GzipFile(filename="", mode="wb", fileobj=output, compresslevel=6, mtime=0) as compressed,
        tarfile.open(fileobj=compressed, mode="w|") as slim,
    ):
        for member in original:
            if member.name in removed:
                continue
            if not member.isfile():
                slim.addfile(member)
                continue
            with original.extractfile(member) as stream:
                if member.name == UNPACK_SCRIPT:
                    payload = filtered_unpack_script(stream.read().decode("utf-8"), removed)
                    member = copy(member)
                    member.pax_headers = {key: value for key, value in member.pax_headers.items() if key != "size"}
                    member.size = len(payload)
                    slim.addfile(member, io.BytesIO(payload))
                else:
                    slim.addfile(member, stream)
    return len(removed)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("publish_dir", type=Path)
    publish = parser.parse_args().publish_dir.resolve(strict=True)
    assets = Path(__file__).resolve().parents[1] / "assets"
    if publish == assets:
        parser.error("publish_dir must be separate from the source assets directory")

    manifest_name = "runtime-assets.json"
    manifest = json.loads((assets / manifest_name).read_text(encoding="utf-8"))
    archive, = (asset for asset in manifest["files"] if asset["name"].endswith(".tar.gz"))
    source = assets / archive["name"]
    if sha256(source) != archive["sha256"].lower():
        raise ValueError(f"SHA-256 mismatch for {source}")
    for asset in manifest["files"]:
        if asset is not archive and sha256(publish / asset["name"]) != asset["sha256"].lower():
            raise ValueError(f"SHA-256 mismatch for staged {asset['name']}")

    # Create staged files directly in publish so they inherit its Windows ACL.
    staging_id = uuid.uuid4().hex
    destination = publish / f".{archive['name']}.{staging_id}.tmp"
    staged_manifest = publish / f".{manifest_name}.{staging_id}.tmp"
    try:
        removed = slim_archive(source, destination)
        archive["sha256"] = sha256(destination)
        with staged_manifest.open("x", encoding="utf-8") as stream:
            stream.write(json.dumps(manifest, indent=2) + "\n")
        size_before = source.stat().st_size
        size_after = destination.stat().st_size
        destination.replace(publish / archive["name"])
        staged_manifest.replace(publish / manifest_name)
    finally:
        destination.unlink(missing_ok=True)
        staged_manifest.unlink(missing_ok=True)
    print(f"Removed {removed:,} files. Runtime archive: {size_before:,} -> {size_after:,} bytes.")


if __name__ == "__main__":
    main()
