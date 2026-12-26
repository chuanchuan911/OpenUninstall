"""Offline smoke check. Parse the workflow and scripts without executing their steps."""
import json
from pathlib import Path
import re
import subprocess

import yaml


ROOT = Path(__file__).resolve().parents[2]
GATE = "./.github/actions/verify-windows"
PACKAGE = "./.github/scripts/Test-PortablePackage.ps1"


class WorkflowLoader(yaml.BaseLoader):
    # Preserve "on" as a string and reject duplicated keys instead of shadowing steps.
    def construct_mapping(self, node, deep=False):
        result = super().construct_mapping(node, deep)
        if len(result) != len(node.value):
            raise ValueError(f"Repeated YAML key near {node.start_mark}")
        return result


def read(path):
    return (ROOT / path).read_text(encoding="utf-8")


def load(path):
    return yaml.load(read(path), Loader=WorkflowLoader)


def mandatory(steps):
    for step in steps:
        assert "if" not in step and "continue-on-error" not in step, step
        if "run" in step:
            assert step["shell"] == "pwsh" and "${{" not in step["run"], step


if not __debug__:
    raise SystemExit("Run without Python optimization to enable assertions")

ci = load(".github/workflows/ci.yml")
release = load(".github/workflows/release.yml")
action = load(f"{GATE}/action.yml")
assert ci["on"] == {event: {"branches": ["main", "master"]} for event in ("push", "pull_request")}
assert release["on"] == {"push": {"tags": ["v*"]}}
for workflow in (ci, release):
    assert workflow["permissions"] == {"contents": "read"}
    mandatory(workflow["jobs"].values())
    job = workflow["jobs"]["build-and-test"]
    assert job["runs-on"] == "windows-latest" and "permissions" not in job
    mandatory(job["steps"])
    checkout, verify = job["steps"]
    assert checkout["uses"].startswith("actions/checkout@")
    assert checkout["with"]["persist-credentials"] == "false" and verify["uses"] == GATE

assert action["runs"]["using"] == "composite"
steps = action["runs"]["steps"]
mandatory(steps)
for group in [steps, *(job["steps"] for workflow in (ci, release) for job in workflow["jobs"].values())]:
    for step in group:
        if "uses" in step and step["uses"] != GATE:
            assert re.fullmatch(r"[\w-]+/[\w-]+@[0-9a-f]{40}", step["uses"]), step["uses"]
assert ci["jobs"]["build-and-test"]["steps"][0]["uses"] == release["jobs"]["build-and-test"]["steps"][0]["uses"]
sdk, node, pnpm, setup, build, web, tests, package, upload = steps
assert sdk["with"]["dotnet-version"] == "8.0.x" and node["with"]["node-version"] == "24"
assert pnpm["with"]["version"] == "11.22.0" and "choco install nsis" in setup["run"]
assert "node tools/build.mjs" in build["run"] and build["env"]["OU_NO_SIGN"] == "1"
builder = read("tools/build.mjs")
assert 'run("pnpm", ["install", "--frozen-lockfile"]' in builder and 'run("pnpm", ["build"]' in builder
assert web["working-directory"] == "web" and "pnpm test" in web["run"]
for project in ("OpenUninstall.Tests", "OpenUninstall.Host.Tests", "OpenUninstall.ProviderAudit.Tests"):
    path = f"src/{project}/{project}.csproj"
    assert (ROOT / path).is_file() and f"dotnet test {path} -c Release -p:Platform=x64" in tests["run"]
assert "--filter" not in tests["run"]
for step in (build, web, tests):
    lines = step["run"].splitlines()
    for command, check in zip(lines[::2], lines[1::2], strict=True):
        assert check == "if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }", command

assert package["run"] == PACKAGE and "process.env.OU_E2E_PACKAGE" in read("tools/test-e2e.mjs")
body = read(PACKAGE)
assert "test_verify_portable.py" in body and "--package $source --zip $zip" in body
assert "python -B tools/check-resources.py" in body
assert 'notices/' in builder and 'notices/' in body
offset = 0
for marker in ("::CreateFromDirectory", "::ExtractToDirectory", "Get-PackageHashes $restored",
               "$env:OU_E2E_PACKAGE = $restored", "node tools/test-e2e.mjs", "$LASTEXITCODE",
               "./tools/test-crash.ps1 -Package $restored", "$check.cleanupVerified",
               "Get-FileHash -LiteralPath $zip", ">> $env:GITHUB_OUTPUT"):
    offset = body.index(marker, offset) + len(marker)
assert upload["uses"].startswith("actions/upload-artifact@") and upload["with"]["if-no-files-found"] == "error"
assert upload["with"]["path"] == "${{ runner.temp }}/OpenUninstall-win-x64-portable.zip"

publish = release["jobs"]["release"]
gate = release["jobs"]["build-and-test"]
assert package["id"] == "package" and action["outputs"]["sha256"]["value"] == "${{ steps.package.outputs.sha256 }}"
assert gate["steps"][-1]["id"] == "verify" and gate["outputs"]["sha256"] == "${{ steps.verify.outputs.sha256 }}"
assert publish["needs"] == "build-and-test" and publish["permissions"] == {"contents": "write"}
mandatory(publish["steps"])
download, create = publish["steps"]
assert download["uses"].startswith("actions/download-artifact@")
assert download["with"]["name"] == upload["with"]["name"]
assert create["env"]["TESTED_SHA256"] == "${{ needs.build-and-test.outputs.sha256 }}"
assert "$env:GITHUB_REF_NAME" in create["run"]
assert create["run"].index("$hash -cne $env:TESTED_SHA256") < create["run"].index("gh release create")
pattern = re.search(r"\$tag -cnotmatch '([^']+)'", create["run"])[1].replace(r"\z", r"\Z")
assert all(re.fullmatch(pattern, tag) for tag in ("v2.0.1", "v2.1.0-rc.1+build.7"))
assert not any(re.fullmatch(pattern, tag) for tag in ('v1"$(whoami)', "v1/other", "v1\n", "v1;cmd"))

# Pass script bodies as data to the PowerShell parser, never as commands.
scripts = [s["run"] for s in [*steps, create] if "run" in s] + [
    body, read("tools/test-crash.ps1"), read("tools/test-render.ps1"), read("tools/measure-startup.ps1")
]
parser = """
$ErrorActionPreference = 'Stop'
foreach ($body in ([Console]::In.ReadToEnd() | ConvertFrom-Json)) {
    $errors = $null
    [void][Management.Automation.Language.Parser]::ParseInput($body, [ref]$null, [ref]$errors)
    if ($errors) { throw ($errors -join [Environment]::NewLine) }
}
"""
subprocess.run(["pwsh", "-NoProfile", "-NonInteractive", "-Command", parser],
               input=json.dumps(scripts), text=True, check=True)
for script in ("tools/build.mjs", "tools/test-e2e.mjs"):
    subprocess.run(["node", "--check", ROOT / script], check=True)
print(f"OK: 3 YAML files, 3 test projects, {len(scripts)} PowerShell bodies, 2 JS syntax checks")
