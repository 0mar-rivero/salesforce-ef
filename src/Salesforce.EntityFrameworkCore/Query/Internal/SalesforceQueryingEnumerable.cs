using System.Collections;
using System.Text.Json;
using Microsoft.EntityFrameworkCore.Query;
using Salesforce.Client;
using Salesforce.EntityFrameworkCore.Query.Expressions;

namespace Salesforce.EntityFrameworkCore.Query.Internal;

public class SalesforceQueryingEnumerable<T>(
    SalesforceQueryContext queryContext,
    SoqlExpression soqlExpression,
    Func<SalesforceQueryContext, JsonElement, T> shaper)
    : IEnumerable<T>, IAsyncEnumerable<T>, IQueryingEnumerable
{
    private readonly SalesforceQueryContext _queryContext = queryContext;
    private readonly SoqlExpression _soqlExpression = soqlExpression;
    private readonly Func<SalesforceQueryContext, JsonElement, T> _shaper = shaper;

    public IEnumerator<T> GetEnumerator() => Enumerator.Create(this);

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        => Enumerator.Create(this, cancellationToken);

    public string ToQueryString()
    {
        var generator = new SalesforceQuerySqlGenerator();
        return generator.Generate(_soqlExpression);
    }

    private sealed class Enumerator : IEnumerator<T>, IAsyncEnumerator<T>
    {
        private readonly SalesforceQueryContext _queryContext;
        private readonly SoqlExpression _soqlExpression;
        private readonly Func<SalesforceQueryContext, JsonElement, T> _shaper;
        private readonly CancellationToken _cancellationToken;

        private SalesforceQueryResult? _currentResult;
        private IEnumerator<JsonElement>? _recordsEnumerator;

        private Enumerator(
            SalesforceQueryContext queryContext,
            SoqlExpression soqlExpression,
            Func<SalesforceQueryContext, JsonElement, T> shaper,
            CancellationToken cancellationToken)
        {
            _queryContext = queryContext;
            _soqlExpression = soqlExpression;
            _shaper = shaper;
            _cancellationToken = cancellationToken;
        }

        public static Enumerator Create(SalesforceQueryingEnumerable<T> enumerable, CancellationToken cancellationToken = default)
            => new(enumerable._queryContext, enumerable._soqlExpression, enumerable._shaper, cancellationToken);

        public T Current => _shaper(_queryContext, _recordsEnumerator!.Current);

        object IEnumerator.Current => Current!;

        public bool MoveNext()
        {
            if (_currentResult == null)
            {
                Initialize();
            }

            while (!_recordsEnumerator!.MoveNext())
            {
                if (_currentResult!.Done || string.IsNullOrEmpty(_currentResult.NextRecordsUrl))
                {
                    return false;
                }

                FetchNextBatch();
            }

            return true;
        }

        public async ValueTask<bool> MoveNextAsync()
        {
            if (_currentResult == null)
            {
                await InitializeAsync();
            }

            while (!_recordsEnumerator!.MoveNext())
            {
                if (_currentResult!.Done || string.IsNullOrEmpty(_currentResult.NextRecordsUrl))
                {
                    return false;
                }

                await FetchNextBatchAsync();
            }

            return true;
        }

        private void Initialize()
        {
            var generator = new SalesforceQuerySqlGenerator();
            var soql = generator.Generate(_soqlExpression, _queryContext.Parameters);
            
            _currentResult = _queryContext.SalesforceClient.ExecuteSoqlAsync(soql, _cancellationToken).GetAwaiter().GetResult();
            _recordsEnumerator = _currentResult.Records.GetEnumerator();
        }

        private async Task InitializeAsync()
        {
            var generator = new SalesforceQuerySqlGenerator();
            var soql = generator.Generate(_soqlExpression, _queryContext.Parameters);
            
            _currentResult = await _queryContext.SalesforceClient.ExecuteSoqlAsync(soql, _cancellationToken);
            _recordsEnumerator = _currentResult.Records.GetEnumerator();
        }

        private void FetchNextBatch()
        {
            var nextUrl = _currentResult!.NextRecordsUrl!;
            var nextResult = _queryContext.SalesforceClient.GetNextRecordsAsync(nextUrl, _cancellationToken).GetAwaiter().GetResult();
            
            _currentResult = nextResult;
            _recordsEnumerator = _currentResult.Records.GetEnumerator();
        }

        private async Task FetchNextBatchAsync()
        {
            var nextUrl = _currentResult!.NextRecordsUrl!;
            var nextResult = await _queryContext.SalesforceClient.GetNextRecordsAsync(nextUrl, _cancellationToken);
            
            _currentResult = nextResult;
            _recordsEnumerator = _currentResult.Records.GetEnumerator();
        }

        public void Reset() => throw new NotSupportedException();

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
