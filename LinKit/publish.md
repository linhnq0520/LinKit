# Publishing to NuGet

Versions are **not** repeated here. Each package's version lives in its own `.csproj`
(`<Version>`), which is the single source of truth, and the produced files already carry it in
their names. Publishing is therefore version-agnostic: pack, then push everything that was packed.

## Prerequisites

- The version in every `LinKit.*.csproj` has been bumped and the release notes are up to date.
- `NUGET_API_KEY` is set in the environment. Never commit the key to the repository.

## 1. Pack

```powershell
cd LinKit
Remove-Item -Recurse -Force artifacts/packages -ErrorAction SilentlyContinue
dotnet pack LinKit.sln -c Release -o artifacts/packages
```

Pack into an empty directory. A folder that still holds a previous build is how an old version
gets pushed by mistake: the push step sends everything it finds.

Every package is expected to contain `README.md`, XML documentation next to each `lib/<tfm>/`
assembly, a `.snupkg` symbol package, and — for `LinKit.Core`, `LinKit.Data` and `LinKit.Grpc` —
the source generator under `analyzers/dotnet/cs` plus its `buildTransitive` targets. The CI `pack`
job enforces this. The two `LinKit.Engine.*` bundles ship a `buildTransitive` guard instead:
`LINKITENGINE001` warns when a project references the bundle and individual LinKit packages at the
same time, which is the usual origin of an NU1605 downgrade error.

The two `LinKit.Engine.*` bundles are the one exception to independent versioning: they carry no
code, so their `<Version>` must equal the `LinKit.Core` version in the same commit. A bundle packed
at any other version would pin an older dependency set while claiming to describe the new release,
and the publish workflow fails the release instead of allowing that.

They differ from every other package in one more way: their dependency list _is_ the package, so it
must not change silently. `ci.yml` compares each bundle's packed dependencies against its profile
and fails on a difference, and `publish.yml` fails when a bundle version does not match the
`LinKit.Core` version that was built.

## Version policy

- A package that changes public API in a breaking way takes a major bump.
- When any package takes a major bump, `LinKit.Core` takes a major bump in the same release, and so
  do both `LinKit.Engine.*` bundles.
- The bundles name a release line, not the semantic version of their children. Without that rule a
  consumer pinned to `LinKit.Engine.Monolith 4.1.5` could receive a breaking `LinKit.Data 3.0.0`
  through what looked like a patch upgrade.
- Everything else is a normal patch or minor bump and needs no coordination.

## 2. Push

```powershell
$source = "https://api.nuget.org/v3/index.json"
$key    = $env:NUGET_API_KEY

Get-ChildItem artifacts/packages/*.nupkg |
    Where-Object { $_.Extension -eq ".nupkg" } |
    ForEach-Object {
        dotnet nuget push $_.FullName --source $source --api-key $key --skip-duplicate
    }

Get-ChildItem artifacts/packages/*.snupkg |
    ForEach-Object {
        dotnet nuget push $_.FullName --source $source --api-key $key --skip-duplicate
    }
```

## 3. Automated path

`.github/workflows/publish.yml` runs on a `v*.*.*` tag: it builds, tests, packs into an empty
directory, validates every package, authenticates to nuget.org via **Trusted Publishing (OIDC)**
(`NuGet/login@v1` in the `Production` GitHub Environment using the `NUGET_USER` repository
variable — no static `NUGET_API_KEY` secret required), pushes the packages, and creates a GitHub
release. Prefer this over publishing by hand.

The validation is per package, because the fourteen packages version independently:

- the file name must match the `id` and `version` inside the package's own nuspec;
- the version must not be older than the one already published on nuget.org (an equal version is
  reported and skipped, so a partially completed release can be re-run);
- the number of produced packages must equal the number of packable projects, so a package that
  silently failed to pack cannot slip through;
- the tag must equal the `LinKit.Core` version, since Core is the package every other one depends
  on and therefore names the release line.

