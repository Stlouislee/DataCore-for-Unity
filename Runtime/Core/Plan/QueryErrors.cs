using System;
using AroAro.DataCore.Model;

namespace AroAro.DataCore.Plan
{
    /// <summary>Base of query errors; <see cref="DataCoreException.Code"/> classifies them (SPEC §7.2 错误分类).</summary>
    public abstract class QueryException : DataCoreException
    {
        protected QueryException(string message, Exception inner = null) : base(message, inner) { }
    }

    /// <summary>The query is malformed or does not fit the data: unknown field, type mismatch, missing parameter.</summary>
    public sealed class QueryValidationException : QueryException
    {
        public QueryValidationException(string message, string path = null)
            : base(path == null ? message : $"{path}: {message}") { Path = path; }

        /// <summary>Where in the plan the problem is, e.g. <c>filter/predicate</c>.</summary>
        public string Path { get; }
        public override string Code => "validation_error";
    }

    /// <summary>The query was valid but failed while running (overflow, failed cast, operator error).</summary>
    public sealed class QueryExecutionException : QueryException
    {
        public QueryExecutionException(string message, Exception inner = null) : base(message, inner) { }
        public override string Code => "execution_error";
    }

    /// <summary>A configured limit stopped the query (result rows, scanned rows, time).</summary>
    public sealed class QueryLimitException : QueryException
    {
        public QueryLimitException(string limit, long value, string message) : base(message)
        {
            Limit = limit;
            Value = value;
        }

        /// <summary><c>max_result_rows</c>, <c>max_scanned_rows</c> or <c>timeout</c>.</summary>
        public string Limit { get; }
        public long Value { get; }
        public override string Code => Limit == "timeout" ? "timeout" : "limit_exceeded";
    }
}
