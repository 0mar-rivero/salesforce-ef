# Contributing

Thanks for helping. Bug reports, fixes and features are welcome. For a larger change, open an issue first, so we can agree on the approach before you write it.

## Building and testing

You need the .NET 10 and .NET 11 SDKs.

```powershell
dotnet build salesforce-ef.slnx
dotnet test salesforce-ef.slnx --filter "FullyQualifiedName!~Sussman.EntityFrameworkCore.Salesforce.Query."
```

The tests need no org. They use mocked HTTP handlers and the in-memory org (`Sussman.EntityFrameworkCore.Salesforce.Testing`). The filter leaves out EF Core's specification tests, which are checked separately (below): many of them use LINQ that SOQL can't express, so they fail by design.

- **Live tests:** tests against a real org are opt-in. See [Live tests](docs/testing.md#live-tests) for the environment variables. Use a developer org or a sandbox: the tests create and delete their own records.
- **Specification tests:** these run against baselines, `tests/Sussman.EntityFrameworkCore.Salesforce.Tests/SpecificationTestBaseline.<framework>.txt`, one per framework. Each baseline lists the tests expected to fail. CI fails when another test fails (a regression), or when a listed one passes (the baseline must keep the improvement). For each framework:

  ```powershell
  dotnet test tests/Sussman.EntityFrameworkCore.Salesforce.Tests -f net10.0 --filter "FullyQualifiedName~Sussman.EntityFrameworkCore.Salesforce.Query." --logger "trx;LogFileName=spec.trx" --results-directory TestResults
  python eng/check-spec-baseline.py TestResults/spec.trx --framework net10.0            # add --update to rewrite the baseline
  ```

## Guidelines

[AGENTS.md](AGENTS.md) describes how the code is organized and the rules it follows:
- Keep Salesforce API concerns in the `Sussman.Salesforce.*` clients and EF Core concerns in the provider.
- Make an unsupported operation fail with an exception that says what to do instead.
- Add a regression test with every fix.
- Keep public APIs small.

Names follow the packages (`Sussman.*`). Extension methods on EF Core, DI and hosting types go in the conventional `Microsoft.*` namespaces.

## Pull requests

- Describe what changes and why, and how you tested it.
- Update the documentation (`README.md`'s quick start, the pages in [`docs/`](docs/README.md)) and `CHANGELOG.md` for anything users see.
- If you change the public API, run `python eng/update-public-api.py` and commit the `PublicAPI.Unshipped.txt` files it updates: CI fails on a change that isn't recorded ([The public API](docs/development.md#the-public-api)).
- Never commit credentials, tokens or data from a real org.
