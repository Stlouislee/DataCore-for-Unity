using System;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;

namespace AroAro.DataCore.Reactive
{
    /// <summary>
    /// Explicit iteration (SPEC §8.2): feedback computations, iterative optimization and
    /// simulation steps are expressed as a bounded loop that feeds each result into the next
    /// step's parameters — never as a cyclic dependency between views.
    /// </summary>
    public static class Dataflow
    {
        /// <param name="step">The plan run at every iteration.</param>
        /// <param name="nextParameters">Parameters for the next step from the previous result (<c>null</c> on the first step).</param>
        /// <param name="converged">Stops when true for (previous, current); optional.</param>
        /// <param name="maxSteps">Upper bound; reaching it is not an error, the last result is returned.</param>
        public static IterationResult Iterate(DataContext context, PlanNode step, Func<QueryResult, ParameterValues> nextParameters,
            int maxSteps, Func<QueryResult, QueryResult, bool> converged = null, QueryOptions options = null)
        {
            if (context == null) throw new ArgumentNullException(nameof(context));
            if (step == null) throw new ArgumentNullException(nameof(step));
            if (maxSteps < 1) throw new ArgumentOutOfRangeException(nameof(maxSteps));
            QueryResult previous = null;
            for (int i = 1; i <= maxSteps; i++)
            {
                options?.Cancellation.ThrowIfCancellationRequested();
                var current = context.Queries.Execute(step, nextParameters?.Invoke(previous), options);
                if (previous != null && converged != null && converged(previous, current)) return new IterationResult(current, i, true);
                previous = current;
            }
            return new IterationResult(previous, maxSteps, converged == null);
        }
    }

    public sealed class IterationResult
    {
        internal IterationResult(QueryResult result, int steps, bool converged)
        {
            Result = result;
            Steps = steps;
            Converged = converged;
        }

        public QueryResult Result { get; }
        public int Steps { get; }

        /// <summary>False if <c>maxSteps</c> ran out before the convergence test passed.</summary>
        public bool Converged { get; }
    }
}
