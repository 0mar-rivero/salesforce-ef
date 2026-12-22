# Documentation

The [README](../README.md) has the quick start and the list of packages. These pages cover each area in detail.

## The EF Core provider

- [Getting started](getting-started.md): namespaces, the Connected App, configuring the context, acting as the signed-in user, samples.
- [Mapping the model](model.md): entities and fields, picklists, record types, compound and geolocation fields, relationships and polymorphic lookups, checking the model against the org, creating the schema in a sandbox.
- [Scaffolding a model](scaffolding.md): the `salesforce-ef` tool and `dotnet ef dbcontext scaffold`, regenerating and merging.
- [Querying](querying.md): the LINQ that translates to SOQL, long queries, query plans, user mode, sync and async, batched queries, raw SOQL, list views, SOSL search and suggestions.
- [Analyzer](analyzer.md): untranslatable LINQ flagged at build time, and its code fixes.
- [Saving](saving.md): change tracking, composite requests and large saves, partial saves, upserts, optimistic concurrency, `ExecuteUpdate`/`ExecuteDelete`.
- [Binary fields and files](files.md): `byte[]` fields, streamed uploads and downloads, files on records.
- [Testing](testing.md): the in-memory org, and the live tests against a real org.

## Salesforce APIs

- [REST API: org data and actions](rest.md): picklist values, recently viewed records and record counts, Event Monitoring log files, Apex REST, Flows and invocable actions, approval processes, quick actions and page layouts.
- [Bulk API 2.0](bulk.md): bulk jobs for saves, `ExecuteUpdate`/`ExecuteDelete`, loading and querying data.
- [SOAP API](soap.md): lead conversion, merges, restores and duplicate rules.
- [Change Data Capture and Platform Events](events.md): the Pub/Sub API, typed entity changes, managed subscriptions, syncing changes through replication.
- [Tooling API](tooling.md): setting up the org, retrieving metadata, running Apex tests, debug logs.
- [GraphQL API](graphql.md)
- [Reports API](reports.md): running reports, matrix reports, dashboards.

## Running in an app

- [Connections, retries and API limits](connections.md): several orgs, per-tenant connections, the HTTP pipeline's retries and timeouts, API limits and budgets.
- [Errors](errors.md): what each layer throws, telling transient from permanent failures, and saves that time out.
- [Logging, tracing and health checks](observability.md)
- [.NET Aspire](aspire.md)
- [Trimming and Native AOT](trimming.md)
- [API compatibility](compatibility.md): what a minor version may change, and mocking the clients.
- [Experimental APIs](experimental.md): what may change in any release, and how to opt in.

## The repository

- [Development](development.md): building, benchmarks, running the tests and the specification baseline, releasing.
- [Contributing](../CONTRIBUTING.md), [changelog](../CHANGELOG.md), [roadmap](../ROADMAP.md).
