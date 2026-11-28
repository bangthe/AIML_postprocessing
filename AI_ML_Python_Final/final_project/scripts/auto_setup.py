"""First-run setup shared by the p1 scripts: no manual package installation is needed.

Each p1 script calls ensure() before importing third-party packages. On the first run it
  1. picks a Python the pinned packages support (3.10 - 3.12, 64-bit). The Python that started the script is used when it
     fits. Otherwise (Windows only) a private Python 3.12 is downloaded into ~/.blazedance_env/python312.
  2. creates ~/.blazedance_env/venv from it (or uses the downloaded Python directly) and installs requirements.txt there,
  3. runs the same script again with that interpreter.
Later runs only check a stamp file and switch to the prepared interpreter. Nothing is installed into the Python you started
with. The environment lives in a short path under the user folder because some package files have very long names
(Windows limits paths to 260 characters). Delete ~/.blazedance_env to set it up again. The first run needs internet.
"""
import hashlib
import os
import platform
import shutil
import struct
import subprocess
import sys
import urllib.request
import zipfile
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
REQUIREMENTS = ROOT / "requirements.txt"
ENV_HOME = Path(os.environ.get("BLAZEDANCE_ENV", Path.home() / ".blazedance_env"))
VENV = ENV_HOME / "venv"
PORTABLE = ENV_HOME / "python312"
PORTABLE_URL = "https://api.nuget.org/v3-flatcontainer/python/3.12.10/python.3.12.10.nupkg"
PORTABLE_SHA256 = "0eb85c2dfccccf1b17352de4c397f69194035b7d37149eacc16f1147d93de3b8"
MARKER = "FINAL_PROJECT_ENV"


def _supported(version=sys.version_info):
    return (3, 10) <= version[:2] <= (3, 12) and struct.calcsize("P") == 8


def _requirements_hash():
    return hashlib.sha256(REQUIREMENTS.read_bytes()).hexdigest()


def _venv_python():
    return VENV / ("Scripts/python.exe" if os.name == "nt" else "bin/python")


def _portable_python():
    return PORTABLE / "tools" / "python.exe"


def _ready(python, home):
    stamp = home / "requirements.stamp"
    return python.is_file() and stamp.is_file() and stamp.read_text().strip() == _requirements_hash()


def _run(command):
    print("  $ " + " ".join(str(c) for c in command), flush=True)
    subprocess.run([str(c) for c in command], check=True)


def _install(python, home):
    print("\n[setup] Installing the packages in requirements.txt (first run only, a few minutes)...", flush=True)
    _run([python, "-m", "pip", "install", "--disable-pip-version-check", "--no-warn-script-location", "-r", REQUIREMENTS])
    (home / "requirements.stamp").write_text(_requirements_hash())
    print("[setup] Packages ready.\n", flush=True)


def _download_portable_python():
    if platform.system() != "Windows" or platform.machine().lower() not in ("amd64", "x86_64"):
        sys.exit(f"[setup] Python {platform.python_version()} cannot install mediapipe 0.10.21. "
                 "Please run this script with Python 3.10, 3.11 or 3.12 (64-bit).")
    print(f"\n[setup] Python {platform.python_version()} is not supported by mediapipe 0.10.21 "
          "(needs 3.10 - 3.12). Downloading a project-local Python 3.12 (about 15 MB)...", flush=True)
    ENV_HOME.mkdir(parents=True, exist_ok=True)
    archive = ENV_HOME / "python312.download"
    with urllib.request.urlopen(PORTABLE_URL, timeout=60) as response, archive.open("wb") as out:
        shutil.copyfileobj(response, out)
    digest = hashlib.sha256(archive.read_bytes()).hexdigest()
    if digest != PORTABLE_SHA256:
        archive.unlink()
        sys.exit("[setup] The downloaded Python archive has an unexpected checksum. Please run again.")
    shutil.rmtree(PORTABLE, ignore_errors=True)
    with zipfile.ZipFile(archive) as package:
        package.extractall(PORTABLE)
    archive.unlink()


def _prepare():
    """Returns the interpreter that has the packages, setting it up if needed."""
    if _ready(_venv_python(), VENV):
        return _venv_python()
    if _ready(_portable_python(), PORTABLE):
        return _portable_python()
    if _supported():
        if not _venv_python().is_file():
            print(f"\n[setup] Creating a virtual environment in {VENV} ...", flush=True)
            _run([sys.executable, "-m", "venv", VENV])
        _install(_venv_python(), VENV)
        return _venv_python()
    if not _portable_python().is_file():
        _download_portable_python()
    _install(_portable_python(), PORTABLE)
    return _portable_python()


def ensure():
    if os.environ.get(MARKER) == "1":
        return
    python = _prepare()
    env = dict(os.environ, **{MARKER: "1", "PYTHONIOENCODING": "utf-8", "PYTHONUTF8": "1"})
    env.pop("PYTHONHOME", None)
    env.pop("PYTHONPATH", None)
    script = Path(sys.argv[0]).resolve()
    try:
        code = subprocess.call([str(python), str(script), *sys.argv[1:]], env=env)
    except KeyboardInterrupt:
        code = 130
    sys.exit(code)
