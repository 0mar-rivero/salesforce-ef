# Security policy

## Supported versions

The packages are previews (`0.x`): fixes go into the latest release only.

## Reporting a vulnerability

Please don't open a public issue. Report it privately through GitHub instead: on the repository's **Security** tab, choose **Report a vulnerability**. Include what's affected, how to reproduce it, and its impact. You'll get an answer within a week.

Never include credentials, access tokens or data from a real org in a report. Use placeholders.

## Scope

These libraries handle Salesforce credentials and tokens, and send queries and records to an org. Issues in how they do that are in scope, for example:
- a secret written to logs, traces or exception messages
- a request sent to the wrong host or user
- the API budget or user mode bypassed

Salesforce's own services, and how your org's security is set up, aren't in scope.
