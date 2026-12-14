using Sussman.Salesforce;
using Sussman.Salesforce.Rest;
namespace Sussman.Salesforce.Client.Sample;

public class Worker(ILogger<Worker> logger, ISalesforceClient salesforceClient) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            if (logger.IsEnabled(LogLevel.Information))
            {
                logger.LogInformation("Worker running at: {time}", DateTimeOffset.Now);
            }

            var r = await salesforceClient.ExecuteSoqlAsync("SELECT Id, CaseNumber, Subject, Status FROM Case LIMIT 10",
                stoppingToken);

            if (logger.IsEnabled(LogLevel.Information))
            {
                logger.LogInformation("Result: {result}", r.Records.Count);
            }
            
            await Task.Delay(1000, stoppingToken);
        }
    }
}