"""package_wheel.py: what a wheel must have, and when there is no build record."""

import json
import platform
import zipfile
from dataclasses import asdict, replace
from pathlib import Path

import pytest

import package_wheel
from package_wheel import Build, PackagingError, TestRun

COMMIT = "c" * 40
NAME = "grainwire-1.2.3-py3-none-any.whl"
PACKAGE = {"grainwire/__init__.py": "x = 1\n", "grainwire/py.typed": ""}
INFO = {
    "grainwire-1.2.3.dist-info/METADATA": "Name: grainwire\nVersion: 1.2.3\nRequires-Python: >=3.9\n"
    "Classifier: Programming Language :: Python :: 3 :: Only\n"
    "Classifier: Programming Language :: Python :: 3.10\n"
    "Classifier: Programming Language :: Python :: 3.9\n"
    "Requires-Dist: websockets<18,>=15\n\nThe README.\n",
    "grainwire-1.2.3.dist-info/licenses/LICENSE": "MIT",
}


class Dist:
    """A directory with a wheel that was built, for 3.9 and 3.10."""

    def __init__(self, path: Path) -> None:
        self.path = path
        write_wheel(path / NAME, PACKAGE | INFO)
        self.sha256 = package_wheel.sha256(path / NAME)
        self.record = path / "grainwire-1.2.3.build.json"
        self._write("wheel.json", Build(NAME, self.sha256, COMMIT, "0.1.0-preview.1"))
        self.run = TestRun(self.sha256, COMMIT, "1", "3.10.4", "17.4", "Linux", "net11.0", passed=300, skipped=1)

    def tested(self, *runs: TestRun) -> None:
        for number, run in enumerate(runs):
            self._write(f"tested-{number}.json", run)

    def _write(self, name: str, content: Build | TestRun) -> None:
        (self.path / name).write_text(json.dumps(asdict(content)), "utf-8")


@pytest.fixture
def dist(tmp_path: Path) -> Dist:
    return Dist(tmp_path)


def write_wheel(path: Path, files: dict[str, str]) -> None:
    with zipfile.ZipFile(path, "w") as archive:
        for name, content in files.items():
            archive.writestr(name, content)


def test_the_record_names_the_wheel_the_gateway_and_every_run(dist: Dist) -> None:
    dist.tested(dist.run, replace(dist.run, python="3.9.20", websockets="15.0", system="Windows", skipped=2))

    assert package_wheel.write_record(dist.path) == dist.record

    assert json.loads(dist.record.read_text("utf-8")) == {
        "package": "grainwire",
        "version": "1.2.3",
        "wheel": {"file": NAME, "sha256": dist.sha256},
        "commit": COMMIT,
        "wireVersion": 1,
        "python": {"requires": ">=3.9", "supported": ["3.9", "3.10"]},
        "dependencies": ["websockets<18,>=15"],
        "gateway": {"commit": COMMIT, "version": "0.1.0-preview.1"},
        "tested": [
            {
                "system": "Linux",
                "python": "3.10.4",
                "websockets": "17.4",
                "gatewayFramework": "net11.0",
                "passed": 300,
                "skipped": 1,
            },
            {
                "system": "Windows",
                "python": "3.9.20",
                "websockets": "15.0",
                "gatewayFramework": "net11.0",
                "passed": 300,
                "skipped": 2,
            },
        ],
    }


def test_there_is_no_record_when_a_supported_python_was_not_tested(dist: Dist) -> None:
    dist.tested(dist.run, replace(dist.run, python="3.9.20"))
    package_wheel.write_record(dist.path)
    dist.tested(dist.run, replace(dist.run, python="3.10.5"))

    with pytest.raises(PackagingError, match=r"No test run with Python 3\.9,"):
        package_wheel.write_record(dist.path)

    assert not dist.record.exists(), "the earlier record is gone"


@pytest.mark.parametrize("field", ["sha256", "commit"])
def test_there_is_no_record_when_a_run_was_of_another_wheel_or_commit(dist: Dist, field: str) -> None:
    other = replace(dist.run, python="3.9.20")
    dist.tested(dist.run, replace(other, sha256="0" * 64) if field == "sha256" else replace(other, commit="d" * 40))

    with pytest.raises(PackagingError, match=r"Python 3\.9\.20 was of another wheel or commit"):
        package_wheel.write_record(dist.path)

    assert not dist.record.exists()


def test_a_run_that_fails_takes_the_earlier_result_and_the_record_away(
    dist: Dist, monkeypatch: pytest.MonkeyPatch
) -> None:
    dist.tested(dist.run, replace(dist.run, python="3.9.20"))
    package_wheel.write_record(dist.path)
    earlier = dist.path / f"tested-{platform.system().lower()}-3.10-highest.json"
    earlier.write_text(json.dumps(asdict(dist.run)), "utf-8")

    def fail(*_: object, **__: object) -> str:
        raise PackagingError("It fails before the first test.")

    monkeypatch.setattr(package_wheel, "clean_commit", lambda: COMMIT)
    monkeypatch.setattr(package_wheel, "run", fail)
    with pytest.raises(PackagingError, match="before the first test"):
        package_wheel.run_tests("3.10", "highest", dist.path)

    assert not dist.record.exists()
    assert not earlier.exists()
    # Also when another run with the same Python passed, with the oldest dependencies, say.
    with pytest.raises(PackagingError, match=r"did not pass: \w+-3\.10-highest\."):
        package_wheel.write_record(dist.path)
    assert not dist.record.exists()


def test_there_is_no_record_when_the_wheel_changed_after_it_was_built(dist: Dist) -> None:
    dist.tested(dist.run, replace(dist.run, python="3.9.20"))
    package_wheel.write_record(dist.path)
    write_wheel(dist.path / NAME, PACKAGE | INFO | {"grainwire/__init__.py": "x = 2\n"})

    with pytest.raises(PackagingError, match="is not the wheel that was built"):
        package_wheel.write_record(dist.path)

    assert not dist.record.exists()


@pytest.mark.parametrize(
    ("packed", "named"),
    [
        ({"grainwire/__init__.py": "x = 1\n"} | INFO, "grainwire/py.typed"),
        (PACKAGE | INFO | {"tests/conftest.py": ""}, "tests/conftest.py"),
        (PACKAGE | INFO | {"grainwire/__init__.py": "x = 2\n"}, "grainwire/__init__.py"),
        (PACKAGE, "no licence"),
    ],
    ids=["a file is missing", "a file is not of the package", "a file differs", "no licence"],
)
def test_a_wheel_has_the_files_of_the_package_and_nothing_else(
    tmp_path: Path, packed: dict[str, str], named: str
) -> None:
    source = tmp_path / "src"
    for name, content in PACKAGE.items():
        (source / name).parent.mkdir(parents=True, exist_ok=True)
        (source / name).write_text(content, "utf-8", newline="\n")
    (source / "grainwire" / "__pycache__").mkdir()
    (source / "grainwire" / "__pycache__" / "client.pyc").write_bytes(b"")
    write_wheel(tmp_path / "right.whl", PACKAGE | INFO)
    write_wheel(tmp_path / "wrong.whl", packed)

    package_wheel.check_contents(tmp_path / "right.whl", source)
    with pytest.raises(PackagingError, match=named):
        package_wheel.check_contents(tmp_path / "wrong.whl", source)


@pytest.mark.parametrize(
    "suite",
    [
        'tests="3" failures="1" errors="0" skipped="0"',
        'tests="3" failures="0" errors="1" skipped="0"',
        'tests="2" failures="0" errors="0" skipped="2"',
    ],
)
def test_a_run_with_a_failure_or_without_a_test_that_passed_is_no_result(tmp_path: Path, suite: str) -> None:
    report = tmp_path / "report.xml"
    report.write_text(f'<testsuites><testsuite name="pytest" {suite}/></testsuites>', "utf-8")

    with pytest.raises(PackagingError, match=r"\d tests passed, \d failed and \d had an error"):
        package_wheel.count_tests(report)


def test_only_a_repository_without_changes_has_a_commit_to_record(tmp_path: Path) -> None:
    def git(*arguments: str) -> str:
        identity = ("-c", "user.name=test", "-c", "user.email=test@example.com", "-c", "commit.gpgsign=false")
        return package_wheel.run("git", *identity, *arguments, cwd=tmp_path, capture=True)

    file = tmp_path / "file.ts"
    git("init", "--quiet")
    (tmp_path / ".gitattributes").write_text("*.ts text eol=lf\n", "utf-8")
    file.write_bytes(b"one\ntwo\n")
    git("add", ".")
    git("commit", "--quiet", "--message", "First.")
    commit = git("rev-parse", "HEAD").strip()

    # As the build on Windows leaves it.
    file.write_bytes(b"one\r\ntwo\r\n")
    assert package_wheel.clean_commit(tmp_path) == commit

    file.write_bytes(b"one\nthree\n")
    with pytest.raises(PackagingError, match=r"file\.ts"):
        package_wheel.clean_commit(tmp_path)
    git("add", ".")
    with pytest.raises(PackagingError, match=r"file\.ts"):
        package_wheel.clean_commit(tmp_path)

    git("reset", "--quiet", "--hard")
    (tmp_path / "new.ts").write_text("", "utf-8")
    with pytest.raises(PackagingError, match=r"new\.ts"):
        package_wheel.clean_commit(tmp_path)
