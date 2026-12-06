using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;

namespace AroAro.DataCore.Compute
{
    /// <summary>
    /// One-call operator execution (SPEC §17.2): <c>await context.Compute.ExecuteAsync("community-detection", graph, options)</c>.
    /// Backend selection follows <see cref="ExecutionOptions"/>; when nothing fits, the call fails
    /// with <see cref="CapabilityNotSupportedException"/> instead of changing algorithm or sending data elsewhere.
    /// </summary>
    public sealed class ComputeFacade
    {
        private readonly DataContext _context;

        internal ComputeFacade(DataContext context) { _context = context; }

        /// <param name="operatorId">Operator name or alias (e.g. <c>community-detection</c>).</param>
        /// <param name="input">
        /// For a single-input operator: a dataset, view or dataset name, a <see cref="Query"/>, a
        /// <see cref="PlanNode"/> or an <see cref="OperatorInput"/>. For several inputs: a dictionary port → any of those.
        /// </param>
        public Task<OperatorResult> ExecuteAsync(string operatorId, object input, ExecutionOptions options = null,
            IReadOnlyDictionary<string, object> parameters = null, CancellationToken cancellation = default)
        {
            var op = _context.Operators[operatorId];
            var inputs = new Dictionary<string, OperatorInput>(StringComparer.Ordinal);
            if (input is IEnumerable<KeyValuePair<string, object>> many)
                foreach (var kv in many) inputs[kv.Key] = ToInput(kv.Value);
            else if (input is IEnumerable<KeyValuePair<string, OperatorInput>> typed)
                foreach (var kv in typed) inputs[kv.Key] = kv.Value;
            else if (input != null)
            {
                var ports = op.Descriptor.Inputs.Where(p => !p.Optional).ToList();
                if (ports.Count != 1) throw new OperatorException($"Operator '{operatorId}' takes {op.Descriptor.Inputs.Count} inputs; pass a dictionary port → input.");
                inputs[ports[0].Name] = ToInput(input);
            }
            var job = _context.Jobs.Run(op.Descriptor.Name, inputs, parameters, options);
            if (cancellation.CanBeCanceled) cancellation.Register(job.Cancel);
            return job.Task;
        }

        private static OperatorInput ToInput(object value) => value switch
        {
            OperatorInput i => i,
            Dataset d => OperatorInput.FromDataset(d.Name),
            string name => OperatorInput.FromDataset(name),
            AroAro.DataCore.Plan.Query q => OperatorInput.FromQuery(q.Plan),
            PlanNode p => OperatorInput.FromQuery(p),
            Reactive.DataView v => OperatorInput.FromDataset(v.Name),
            _ => throw new ArgumentException($"Cannot use {value?.GetType().Name ?? "null"} as operator input.")
        };
    }
}
