# Security Scanning

The server image is scanned for vulnerabilities in two places:

| Scanner | Where | Data source |
|---|---|---|
| **Trivy** | GitHub Actions (`.github/workflows/trivy.yml`) and locally | Public advisories (GitHub Advisory DB, NVD, OS vendor feeds) |
| **Aikido** | Downstream, on the ACP images in `superoffice.azurecr.io` | Public advisories **plus** Aikido's own "Pre-CVE" advisories (`AIKIDO-YYYY-NNNNN`) |

Trivy is the early gate in this repository. Aikido remains the source of truth for the
deployed images: its `AIKIDO-*` advisories are not in public feeds, so Trivy (and
`dotnet list package --vulnerable`) will not report them. Look those up at
`https://intel.aikido.dev/packages/nuget/<PackageName>`.

## What CI does

`.github/workflows/trivy.yml` runs on pull requests to `main`, on pushes to
`main`/`staging`/`uat`/`production`, weekly (new CVEs are published against unchanged
images), and on demand:

- **Repo scan**: Dockerfile misconfigurations and committed secrets.
- **Image scan**: builds `Dockerfile.production` and scans OS packages and NuGet
  dependencies. All severities are uploaded to the GitHub Security tab; the job
  **fails on CRITICAL/HIGH findings that have a fix available**.

## Running Trivy locally

Requires Docker. From the repository root:

```powershell
docker build --pull -f XiansAi.Server.Src/Dockerfile.production -t xiansai-server:scan XiansAi.Server.Src
```

```powershell
docker run --rm -v //var/run/docker.sock:/var/run/docker.sock -v trivycache:/root/.cache aquasec/trivy:0.69.3 image --scanners vuln --severity CRITICAL,HIGH --ignore-unfixed xiansai-server:scan
```

Drop `--severity` and `--ignore-unfixed` for the full report. Use `--pull` when building
so the scan reflects the current `aspnet:10.0` base image (the .NET runtime and Ubuntu
packages come from it, not from this repository).

To scan dependency files and the Dockerfile without building an image:

```powershell
docker run --rm -v "${PWD}:/src:ro" -v trivycache:/root/.cache aquasec/trivy:0.69.3 fs --scanners vuln,misconfig,secret /src
```

## Fixing findings

- **.NET runtime (`Microsoft.AspNetCore.App.Runtime`, `Microsoft.NETCore.App.Runtime`)**:
  comes from the `mcr.microsoft.com/dotnet/aspnet:10.0` base image. Rebuild with
  `--pull`; no code change is needed once Microsoft has published the patched image.
- **Ubuntu packages**: `Dockerfile.production` runs `apt-get upgrade` in the base stage,
  so a rebuild picks up every published Ubuntu security fix.
- **NuGet packages**: bump to the lowest fixed version, staying within the current major
  version where possible. For transitive packages, add a direct `PackageReference` pin
  in `XiansAi.Server.csproj` with a comment naming the advisory it fixes.

## Accepting a risk

If a finding cannot be fixed (no patched version) or is not exploitable, record it:

- **Trivy**: add the ID to `.trivyignore` at the repository root with a justification
  and an `exp:` date.
- **Aikido**: mark the issue as ignored / not exploitable in Aikido with the same
  justification.
