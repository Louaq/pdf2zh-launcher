"""Check that the bundled Python environment satisfies the Server requirements."""
from importlib.metadata import PackageNotFoundError, version
from pathlib import Path


def check_requirements() -> str:
    try:
        import flask, pymupdf, toml  # noqa: F401
        from packaging.requirements import Requirement  # noqa: F401
        from pypdf import PdfReader  # noqa: F401
    except (ImportError, OSError) as error:
        print(f"Cannot import a Server dependency: {error}")
        return "unavailable"

    state = "ready"
    for line in Path("requirements.txt").read_text(encoding="utf-8-sig").splitlines():
        line = line.partition("#")[0].strip()
        if not line:
            continue
        requirement = Requirement(line)
        if requirement.marker and not requirement.marker.evaluate():
            continue
        try:
            installed = version(requirement.name)
        except PackageNotFoundError:
            print(f"Server dependency is missing: {requirement}.")
            return "unavailable"
        if not requirement.specifier.contains(installed, prereleases=True):
            print(f"Server declares {requirement}; the bundled environment has {installed}.")
            state = "version-mismatch"
    return state


if __name__ == "__main__":
    print("PDF2ZH_REQUIREMENTS=" + check_requirements())
