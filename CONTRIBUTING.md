# Contributing

Thanks for helping. Bug reports, fixes and features are welcome. For a larger change, open an issue first, so we can agree on the approach before you write it.

## Building and testing

You need the .NET 10 and .NET 11 SDKs.

```powershell
dotnet build salesforce-ef.slnx
dotnet test salesforce-ef.slnx
```

The tests need no org. They use mocked HTTP handlers, the in-memory org (`Sussman.EntityFrameworkCore.Salesforce.Testing`) and EF Core's specification tests.

- **Live tests:** tests against a real org are opt-in. See [Live tests](README.md#live-tests) for the environment variables. Use a developer org or a sandbox: the tests create and delete their own records.
- **Specification tests:** these run against baselines (`eng/`). If a change makes more of them pass, update the baseline as `eng/check-spec-baseline.py` describes.

## Guidelines

[AGENTS.md](AGENTS.md) describes how the code is organized and the rules it follows:
- Keep Salesforce API concerns in the `Sussman.Salesforce.*` clients and EF Core concerns in the provider.
- Make an unsupported operation fail with an exception that says what to do instead.
- Add a regression test with every fix.
- Keep public APIs small.

Names follow the packages (`Sussman.*`). Extension methods on EF Core, DI and hosting types go in the conventional `Microsoft.*` namespaces.

## Pull requests

- Describe what changes and why, and how you tested it.
- Update `README.md` and `CHANGELOG.md` for anything users see.
- Never commit credentials, tokens or data from a real org.
