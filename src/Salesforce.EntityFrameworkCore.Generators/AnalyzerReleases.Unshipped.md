; Unshipped analyzer release
; https://github.com/dotnet/roslyn-analyzers/blob/main/src/Microsoft.CodeAnalysis.Analyzers/ReleaseTrackingAnalyzers.Help.md

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
SFEF001 | Salesforce.EntityFrameworkCore | Error | Polymorphic struct must be partial
SFEF002 | Salesforce.EntityFrameworkCore | Error | Polymorphic lookup type must be an entity class
SFEF003 | Salesforce.EntityFrameworkCore | Error | Polymorphic struct can't be generic
