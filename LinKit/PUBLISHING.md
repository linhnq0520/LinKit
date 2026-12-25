# Git & NuGet release guide

This is the maintainer guide for the LinKit repository. It covers the day-to-day Git workflow, how a release is
versioned, how packages are built and tested, and how they are published to nuget.org from CI or from a workstation.

The interactive HTML version is [`docs/git-handbook-linkit.html`](../docs/git-handbook-linkit.html). The workflow
definitions are [`.github/workflows/ci.yml`](../.github/workflows/ci.yml) and
[`.github/workflows/publish.yml`](../.github/workflows/publish.yml).

## 1. Repository layout

| Path | Purpose |
| --- | --- |
| `LinKit/` | .NET solution, runtime libraries, generators, samples and tests. |
| `LinKit/LinKit.sln` | Build/test/pack entry point. |
| `LinKit/Directory.Build.props` | AOT/trimming, XML docs, SourceLink, package metadata and shared analyzers. |
| `LinKit/Directory.Packages.props` | Central package versions for the repository. |
| `LinKit/LinKit.*/*.csproj` | One project per package/bundle. The project version is the release source of truth. |
| `.github/workflows/ci.yml` | Pull-request/main build, tests, coverage and package validation. |
| `.github/workflows/publish.yml` | Tag-triggered NuGet.org publish and GitHub Release. |
| `docs/git-handbook-linkit.html` | Long-form Git/NuGet handbook for maintainers. |
| `artifacts/packages/` | Local pack output (ignored by Git). |

## 2. Daily Git workflow

```powershell
git status --short
git diff
git diff --cached
git add path/to/file
git commit -m "feat(generator): keep Result<T> payload typed for AOT"
git push origin <branch>
```

Recommended rules:

- Commit one logical change per commit. Do not mix a release bump, generated files and feature work in one commit.
- Use Conventional Commits: `feat`, `fix`, `perf`, `refactor`, `test`, `docs`, `build`, `ci`, `chore`.
- Run `dotnet build` and the relevant tests before committing. The full gate is described below.
- Never commit secrets, `.tmp-*`, `bin/`, `obj/`, `artifacts/packages/` or personal NuGet keys.
- Do not force-push a release branch or a tag that has already been published.
- Release tags are annotated and immutable: `v<major>.<minor>.<patch>`.

## 3. Versioning rules

- Each runtime package has its own `<Version>` in its `.csproj`; packages are versioned independently.
- `LinKit.Engine.Monolith` and `LinKit.Engine.Microservice` are bundles only. Both must use exactly the
  `LinKit.Core` version in the same release commit.
- A tag only triggers publishing. The generated package file must match the tag; `publish.yml` rejects a tag that
  does not name the packed `LinKit.Core` version.
- NuGet.org versions are immutable. Never reuse a version; publish the next patch instead.
- Update `CHANGELOG.md`, the package `README.md`, and the `quoclinh-web` docs (English + Vietnamese) in the same
  release commit.

Example version bump:

```xml
<Version>4.1.2</Version>
<PackageReleaseNotes>https://quoclinh.id.vn/docs/linkit</PackageReleaseNotes>
<PackageProjectUrl>https://quoclinh.id.vn/docs/linkit</PackageProjectUrl>
```

Also bump `LinKit.Engine.Monolith` and `LinKit.Engine.Microservice` to `4.1.2` when `LinKit.Core` changes.

## 4. Full local gate

Run from the repository root (`E:\Workspace\My\LinKit`):

```powershell
dotnet restore LinKit/LinKit.sln

dotnet build LinKit/LinKit.sln --no-restore -c Release `
  -warnaserror:RS2002,RS2007,IL2026,IL2060,IL2067,IL2072,IL2075,IL2091,IL3050

dotnet test LinKit/LinKit.sln --no-build -c Release
```

CI also runs coverage, provider integration tests, samples and the Native AOT smoke app. A local green build is not a
substitute for those jobs.

Optional AOT check (requires the C++ desktop workload and a RID):

```powershell
dotnet publish LinKit/Test/LinKit.AotSmoke/LinKit.AotSmoke.csproj -c Release -r win-x64
.\LinKit\Test\LinKit.AotSmoke\bin\Release\net10.0\win-x64\publish\LinKit.AotSmoke.exe
```

## 5. Pack and inspect

Always start from an empty output directory so a stale package cannot be pushed:

```powershell
if (Test-Path artifacts/packages) { Remove-Item artifacts/packages -Recurse -Force }
dotnet pack LinKit/LinKit.sln -c Release -o artifacts/packages
Get-ChildItem artifacts/packages
```

Check a package:

```powershell
unzip -l artifacts/packages/LinKit.Core.4.1.2.nupkg
unzip -p artifacts/packages/LinKit.Core.4.1.2.nupkg '*.nuspec'
```

Each package should contain:

- `README.md`;
- XML documentation under `lib/<tfm>/`;
- `analyzers/dotnet/cs/` for the packages that ship a generator;
- `buildTransitive/` for the Engine bundle guard when applicable;
- a `.snupkg` symbol package alongside `.nupkg`.

Smoke-test the local packages before publishing:

```powershell
dotnet new console -n LinKit.PackageSmoke -o .tmp-package-smoke
dotnet add .tmp-package-smoke package LinKit.Core --version 4.1.2 --source artifacts/packages
dotnet build .tmp-package-smoke -c Release
Remove-Item .tmp-package-smoke -Recurse -Force
```

## 6. Publish from CI (recommended)

`publish.yml` runs on:

- a pushed annotated tag `v*.*.*`; and
- manual `workflow_dispatch` with `dry_run=true` by default.

What the job does:

1. Restores, builds with the AOT/trim analyzer warnings as errors, and runs the test suite.
2. Packs into a clean `artifacts/packages`.
3. Verifies that the tag matches the packed `LinKit.Core` version.
4. Verifies each package file name against its `.nuspec` and refuses a version older than the latest on nuget.org.
5. Verifies both Engine bundles match the Core version.
6. Uploads the packages as a workflow artifact.
7. Exchanges an OIDC token through `NuGet/login@v1` for a short-lived API key.
8. Pushes `.nupkg` and `.snupkg` with `--skip-duplicate`.
9. Creates a GitHub Release with the packages attached.

One-time GitHub configuration:

| Setting | Value |
| --- | --- |
| Environment | `Production`, with required reviewers |
| Repository variable | `NUGET_USER` = your nuget.org username |
| Job permissions | `contents: write`, `id-token: write` |
| Secret | No static NuGet API key is needed with Trusted Publishing |

Release sequence:

```powershell
git status --short
git add -A
git commit -m "chore(release): prepare v4.1.2"
git push origin main

# Wait for CI on main to pass
gh run list --workflow ci.yml

# Dry-run the publish workflow
gh workflow run publish.yml -f dry_run=true
gh run watch

# Create and push the real tag
git tag -a v4.1.2 -m "Release v4.1.2"
git push origin v4.1.2
gh run watch
```

## 7. Manual publish (fallback)

Use this only when CI/OIDC is unavailable. Prefer a scoped API key and an environment variable; never commit the key.

```powershell
$env:NUGET_API_KEY = "<nuget-api-key>"

Get-ChildItem artifacts/packages/*.nupkg | ForEach-Object {
    dotnet nuget push $_.FullName `
      --api-key $env:NUGET_API_KEY `
      --source https://api.nuget.org/v3/index.json `
      --skip-duplicate
}

Get-ChildItem artifacts/packages/*.snupkg | ForEach-Object {
    dotnet nuget push $_.FullName `
      --api-key $env:NUGET_API_KEY `
      --source https://api.nuget.org/v3/index.json `
      --skip-duplicate
}
```

Use the same version and the same package set that CI built. Do not repack after modifying a `.csproj` without
re-running build/test.

## 8. Troubleshooting

| Symptom | Cause | Fix |
| --- | --- | --- |
| `403 Forbidden` | Invalid/expired key or missing push scope | Create a key with “Push new packages and package versions”; verify the account. |
| `409 Conflict` | Version already exists | Bump the version; NuGet does not allow overwrite. Use `--skip-duplicate` only for retries. |
| `NU1605` after installing bundles | Mixing a bundle and a standalone package at different versions | Use either the bundle or standalone packages from one release line. |
| Publish fails “tag does not match” | Tag differs from `LinKit.Core` package | Fix the tag or bump Core and repack. |
| Missing README/analyzer in package | Wrong pack metadata or stale output | Clean `artifacts/packages`, rebuild, repack, inspect with `unzip -l`. |
| `.snupkg` absent from nuget.org | Symbols not pushed | Push the `.snupkg` files with the same key. |
| AOT publish fails | Missing C++ linker/workload or a real AOT regression | Install the Native AOT prerequisites and investigate the actual analyzer/publish error. |

## 9. Unlist and rollback

NuGet.org does not support overwriting a published version. If a release is broken:

1. Unlist the affected versions so new installs do not select them.
2. Keep the tag/history intact; do not rewrite a published tag.
3. Publish a fixed patch version.
4. Document the reason in `CHANGELOG.md` and the GitHub Release notes.

```powershell
dotnet nuget delete LinKit.Core 4.1.2 `
  --source https://api.nuget.org/v3/index.json `
  --non-interactive
```

## 10. Release checklist

- [ ] Feature/fix PR merged and CI green.
- [ ] `dotnet build` and `dotnet test` green locally.
- [ ] Version bumped in the changed `.csproj` files.
- [ ] Engine bundles bumped with Core when Core changes.
- [ ] `CHANGELOG.md` and package `README.md` updated.
- [ ] `quoclinh-web` docs updated in both English and Vietnamese.
- [ ] `artifacts/packages` cleaned and repacked.
- [ ] Package contents inspected (`README`, XML docs, analyzers, nuspec).
- [ ] Local package smoke test passed.
- [ ] `publish.yml` dry-run green.
- [ ] Annotated tag `v<version>` created and pushed.
- [ ] `publish.yml` publish job green.
- [ ] GitHub Release and nuget.org versions verified.

