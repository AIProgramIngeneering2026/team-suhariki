"""Start a local Compose instance with persistent development credentials."""
import os
from pathlib import Path
import secrets
import shutil
import subprocess


def compose():
    if shutil.which("docker-compose"):
        return ["docker-compose"]
    return ["docker", "compose"]


if __name__ == "__main__":
    root = Path(__file__).resolve().parent
    os.chdir(root)
    if not Path(".env").exists():
        template = Path(".env.example").read_text(encoding="utf-8")
        for key in ("DB_PASSWORD", "JWT_SECRET"):
            template = template.replace(f"{key}=\n", f"{key}={secrets.token_hex(32)}\n")
        with open(".env", "x", encoding="utf-8", opener=lambda path, flags: os.open(path, flags, 0o600)) as f:
            f.write(template)
    subprocess.run([*compose(), "up", "-d", "--build"], check=True)
