using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace AroAro.DataCore.Plan
{
    /// <summary>What a query is about to touch, for authorization (SPEC §7.2 权限检查, §19).</summary>
    public sealed class QueryAccess
    {
        internal QueryAccess(PlanNode plan, IReadOnlyCollection<string> datasets, bool usesRemote, IReadOnlyCollection<string> engines)
        {
            Plan = plan;
            Datasets = datasets;
            UsesRemoteExecution = usesRemote;
            Engines = engines;
        }

        public PlanNode Plan { get; }

        /// <summary>Datasets, named queries and sources read.</summary>
        public IReadOnlyCollection<string> Datasets { get; }

        public bool UsesRemoteExecution { get; }

        /// <summary>Engines that will run parts of the plan (<c>managed</c>, provider names).</summary>
        public IReadOnlyCollection<string> Engines { get; }
    }

    /// <summary>
    /// Decides whether a query may run (SPEC §19 Authorization). Called after validation and
    /// planning, before any data is read; throw to refuse. This is a client-side check — remote
    /// data must still be protected by the server (SPEC §19).
    /// </summary>
    public interface IQueryAuthorizer
    {
        void Authorize(QueryAccess access);
    }

    /// <summary>The query was refused by an <see cref="IQueryAuthorizer"/>.</summary>
    public sealed class QueryAccessDeniedException : QueryException
    {
        public QueryAccessDeniedException(string message) : base(message) { }
        public override string Code => "access_denied";
    }

    /// <summary>
    /// A query or compute engine that can run whole plan subtrees (SPEC §20 <c>IExecutionProvider</c>):
    /// a GPU kernel, an embedded analytical database, a remote service. The managed engine
    /// validates the subtree and fixes its output fields first; the provider must return exactly
    /// those fields, and the same rows the managed engine would.
    /// </summary>
    public interface IExecutionProvider
    {
        string Name { get; }

        /// <summary>Whether the provider sends data off the device (needs <see cref="QueryOptions.AllowRemoteExecution"/>).</summary>
        bool IsRemote { get; }

        /// <summary>True if the provider can run this subtree (checked from the root down; the first match wins).</summary>
        bool CanExecute(PlanNode plan);

        /// <summary>Rows of the subtree, in the validated output fields' order.</summary>
        IEnumerable<object[]> Execute(PlanNode plan, IReadOnlyList<QueryField> fields, ParameterValues parameters, CancellationToken ct);
    }

    /// <summary>Runs a subtree on an <see cref="IExecutionProvider"/>.</summary>
    internal sealed class ProviderOp : PhysicalNode
    {
        private readonly IExecutionProvider _provider;
        private readonly PlanNode _plan;

        public ProviderOp(IExecutionProvider provider, PlanNode plan, IReadOnlyList<QueryField> fields) : base(plan.Operator, fields)
        {
            _provider = provider;
            _plan = plan;
        }

        public override string Engine => _provider.Name;
        public override string Detail => "subtree";

        private protected override IEnumerable<object[]> Produce(QueryEnvironment env)
        {
            foreach (var row in _provider.Execute(_plan, Fields, env.Parameters, env.Options.Cancellation))
            {
                if (row.Length != Fields.Count) throw new QueryExecutionException($"Provider '{_provider.Name}' returned {row.Length} values for {Fields.Count} fields.");
                yield return row.Select((v, i) => Model.DataValues.Normalize(v, Fields[i].Type)).ToArray();
            }
        }
    }
}
