; Unshipped analyzer release
; https://github.com/dotnet/roslyn-analyzers/blob/main/src/Microsoft.CodeAnalysis.Analyzers/ReleaseTrackingAnalyzers.Help.md

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
SFEF001 | Sussman.EntityFrameworkCore.Salesforce | Error | Polymorphic struct must be partial
SFEF002 | Sussman.EntityFrameworkCore.Salesforce | Error | Polymorphic lookup type must be an entity class
SFEF003 | Sussman.EntityFrameworkCore.Salesforce | Error | Polymorphic struct can't be generic
SFEF004 | Sussman.EntityFrameworkCore.Salesforce | Error | Polymorphic lookup needs its types
SFEF005 | Sussman.EntityFrameworkCore.Salesforce | Error | Polymorphic struct's Value can't be generated or set
SFEF101 | Sussman.EntityFrameworkCore.Salesforce | Warning | LINQ operator can't be translated to SOQL
SFEF102 | Sussman.EntityFrameworkCore.Salesforce | Warning | Filter can't be translated to SOQL
SFEF103 | Sussman.EntityFrameworkCore.Salesforce | Warning | Last and ElementAt need an order
