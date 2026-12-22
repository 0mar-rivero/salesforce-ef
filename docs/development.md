# Development

## Building the Solution

```powershell
dotnet build salesforce-ef.slnx
```

## Benchmarks

`benchmarks/Sussman.Salesforce.Benchmarks` (BenchmarkDotNet) measures the provider's and clients' own work with responses served from memory:
- LINQ queries materialized as tracked entities, untracked entities and projections
- reading Bulk API query results
- decoding and encoding Pub/Sub events

```powershell
dotnet run -c Release --project benchmarks/Sussman.Salesforce.Benchmarks -- --filter '*'
```

## Running Tests

Tests use a mocked Salesforce client or mocked HTTP handlers; no org is needed.

```powershell
dotnet test salesforce-ef.slnx
```

The EF Core specification tests (`Sussman.EntityFrameworkCore.Salesforce.Query.Northwind*`: the Where, Select, aggregate operators, GroupBy, miscellaneous, Include (also no-tracking, string and `EF.Property` paths) and navigations suites) answer queries from the Northwind test data through an in-memory SOQL evaluator (`InMemorySoqlExecutor`), which follows parent relationship paths and child subqueries, so they check results, not just translation. Northwind's customers and orders are a lookup (`Order.Customer`, child relationship `Orders`); its other relationships use int and composite keys that no Salesforce relationship can, so the fixture removes them. Many tests use LINQ that SOQL can't express, or those removed navigations, so they're expected to fail. `tests/Sussman.EntityFrameworkCore.Salesforce.Tests/SpecificationTestBaseline.<framework>.txt` lists them, one baseline per EF Core version (the .NET 10 build runs EF Core 10's suite, the .NET 11 build EF Core 11's).

CI (`.github/workflows/ci.yml`) runs on every push to `master`/`initial` and on pull requests:

- the unit tests, which must all pass:

  ```powershell
  dotnet test salesforce-ef.slnx --filter "FullyQualifiedName!~Sussman.EntityFrameworkCore.Salesforce.Query."
  ```

- the specification tests, compared with the baseline by `eng/check-spec-baseline.py`. It fails on a test that newly fails (a regression) and on a baseline test that now passes (so the baseline keeps up with improvements). After a change that makes tests pass, regenerate the baseline with the commands at the top of the baseline file.

## The Public API

Each library lists its public API in `PublicAPI.Shipped.txt` (what a stable release has) and `PublicAPI.Unshipped.txt` (changes since), checked by [PublicApiAnalyzers](https://github.com/dotnet/roslyn/blob/main/src/RoslynAnalyzers/PublicApiAnalyzers/PublicApiAnalyzers.Help.md). A change that isn't recorded is a warning in a local build and an error in CI: `RS0016` for something added, `RS0017` for something removed (a changed signature is both). To record it, run this and commit the files with the change:

```powershell
python eng/update-public-api.py          # "-- -m:1" at the end for a machine with little memory
```

- The diff of these files is the API change to review. Something there that shouldn't be public is best made `internal` before it's released.
- After a rebase or merge, run it again: git keeps both sides' lines (`merge=union` in `.gitattributes`), and this rewrites the list.
- One list covers .NET 10 and .NET 11. A public API in only one of them (under `#if NET11_0_OR_GREATER`) isn't supported: the command names it, fails and records nothing. Give both frameworks the same API (where it can't work, it can throw), or make it `internal`.
- `.Internal` namespaces aren't tracked. They're listed in `eng/PublicApi.globalconfig`; the command fails when a new one isn't.
- A new library is checked without any setup: run the command to create its files.

Packing also runs [package validation](https://learn.microsoft.com/dotnet/fundamentals/apicompat/package-validation/overview), which checks that the .NET 11 build has the .NET 10 build's API. It doesn't leave out `.Internal` namespaces. When it reports only such types, or an intended break, record the exception in the project's `CompatibilitySuppressions.xml`, and commit it:

```powershell
dotnet pack src/<project> -p:ApiCompatGenerateSuppressionFile=true
```

The Design package has one: EF Core 11 moved `IOperationReporter`, a constructor parameter of an internal type, to another namespace.

## Package Versions

The packages use each other's internals (`InternalsVisibleTo`), so each is packed with a dependency on the others' exact version (`[0.1.0]`): the `PackExactProjectReferenceVersions` target in `Directory.Build.targets`. CI and the release workflow check the packed packages:

```powershell
dotnet pack salesforce-ef.slnx --configuration Release --output artifacts
python eng/check-package-versions.py artifacts
```

The same script checks that each library has its documentation file (`.xml`) beside it, for IntelliSense (`GenerateDocumentationFile` in `Directory.Build.props`).

So all the packages are released together, with one version, also when only one changed.

## Documentation links

CI checks the links between the Markdown files, their anchors included, and that `README.md`, which NuGet.org shows, has only absolute ones: `python eng/check-doc-links.py`.

## Releasing

The **Release** workflow publishes the packages:

1. Add the version's section to `CHANGELOG.md` (`## 0.1.0-preview.2`), and set `<Version>` in `Directory.Build.props` and `<SalesforceVersion>` in `docs/getting-started.md` to it, on `master`.
2. Push a tag with the version, e.g. `git tag v0.1.0-preview.2 && git push origin v0.1.0-preview.2`. The tag's version (without the `v`) is the packages' version; a version with a suffix (`-preview.2`) is a prerelease.
3. The workflow builds, runs the unit and specification tests, packs the packages with that version, and pushes them to NuGet.org. Then it creates a GitHub release with the packages and the changelog's section as its notes (or generated notes, without one). Only tags on commits that are on `master` are published.

For a stable version (`0.1.0`, not a preview), also:

- **Before the tag,** in the commit that sets the version: `python eng/update-public-api.py`, then `python eng/update-public-api.py --ship`, which moves the API to `PublicAPI.Shipped.txt`. Until 0.1.0, everything stays unshipped.
- **After it's on NuGet.org:** set `PackageValidationBaselineVersion` in `Directory.Build.props` to it, so packing compares the packages with the released ones. Delete the suppressions the new baseline makes unnecessary. A package added after that release has no baseline yet: set the property to empty in its project until it's released.

It publishes with NuGet.org's [trusted publishing](https://learn.microsoft.com/nuget/nuget-org/trusted-publishing), so there's no API key to store or rotate. GitHub's OIDC token for the run is exchanged for a NuGet.org key valid for an hour. Set it up once:

1. **On NuGet.org** (signed in as the account that will own the packages), open *Trusted Publishing*. Add a policy for GitHub Actions: owner `0mar-rivero`, repository `salesforce-ef`, workflow file `release.yml`, environment `nuget`. The first push creates the `Sussman.*` packages under that account. Reserving the `Sussman` ID prefix is optional (it's requested from NuGet.org); with it, only that account can publish `Sussman.*` IDs.
2. **On GitHub**, in *Settings → Secrets and variables → Actions → Variables*, add `NUGET_USER`: the NuGet.org profile name. Then in *Settings → Environments*, create `nuget`. Add yourself as a required reviewer, so every publish waits for your approval, and limit it to tags matching `v*`.
3. **Also on GitHub**, in *Settings → Code security*, enable *Private vulnerability reporting*. `SECURITY.md`, the code of conduct and the issue chooser send private reports there.

Run it by hand (Actions → Release → Run workflow) with a version to build and pack without publishing, e.g. to check a release before tagging it. To publish by hand (e.g. after a failed push), run it on the release's tag with "Publish" ticked. Re-runs skip packages already on NuGet.org and update the existing GitHub release.
