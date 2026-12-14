// Benchmarks of the provider's and clients' own work, without Salesforce: responses come from memory, so they measure
// translation, SOQL generation, materialization and parsing, not the network.
//
//   dotnet run -c Release --project benchmarks/Sussman.Salesforce.Benchmarks                 (pick benchmarks)
//   dotnet run -c Release --project benchmarks/Sussman.Salesforce.Benchmarks -- --filter '*'  (all of them)

using BenchmarkDotNet.Running;

BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args);
