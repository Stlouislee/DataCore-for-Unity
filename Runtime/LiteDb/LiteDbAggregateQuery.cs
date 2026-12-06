using System;
using System.Collections.Generic;
using AroAro.DataCore.Query;

namespace AroAro.DataCore.LiteDb
{
    /// <summary>
    /// A grouped aggregation computed by LiteDB rather than by materialising every row.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Only the parts LiteDB can compute identically to <see cref="InMemoryAggregateQuery"/> are
    /// pushed down: the row filter, the grouping, and the measures. <c>HAVING</c>, ordering and
    /// the limit are applied here, on the handful of rows the engine returns, using the same rules
    /// as the reference implementation — pushing them into SQL would buy nothing and would put
    /// three more chances to disagree between the two answers.
    /// </para>
    /// <para>
    /// If anything cannot be expressed once the query is executed — a filter the compiler
    /// declines, a grouping the collation would merge — the whole query falls back to the
    /// in-memory reference. The decision is made per execution, so a query that is fine today does
    /// not become wrong when tomorrow's data breaks an assumption.
    /// </para>
    /// </remarks>
    sealed class LiteDbAggregateQuery : IAggregateQuery
    {
        readonly LiteDbTabularDataset _dataset;
        readonly List<GroupKey> _keys;
        readonly List<AggregateSpec> _measures;

        Predicate _where = Predicate.True;
        Predicate _having = Predicate.True;

        /// <summary>
        /// Whether the last execution ran in the engine rather than falling back.
        /// </summary>
        /// <remarks>
        /// Exists so the equivalence tests can tell "the two paths agree" from "there was only
        /// ever one path". Not part of the query contract.
        /// </remarks>
        internal bool LastRunUsedEngine { get; private set; }

        readonly List<(string Alias, SortDirection Direction)> _ordering =
            new List<(string Alias, SortDirection Direction)>();
        int _limit = -1;

        internal LiteDbAggregateQuery(
            LiteDbTabularDataset dataset,
            List<GroupKey> keys,
            List<AggregateSpec> measures)
        {
            _dataset = dataset ?? throw new ArgumentNullException(nameof(dataset));
            _keys = keys;
            _measures = measures;
        }

        /// <inheritdoc/>
        public IAggregateQuery Where(Predicate predicate)
        {
            _where = Predicate.And(_where, predicate);
            return this;
        }

        /// <inheritdoc/>
        public IAggregateQuery Having(Predicate predicate)
        {
            _having = Predicate.And(_having, predicate);
            return this;
        }

        /// <inheritdoc/>
        public IAggregateQuery OrderBy(string alias, SortDirection direction = SortDirection.Ascending)
        {
            if (!string.IsNullOrWhiteSpace(alias))
            {
                _ordering.Add((alias, direction));
            }

            return this;
        }

        /// <inheritdoc/>
        public IAggregateQuery Limit(int count)
        {
            _limit = count;
            return this;
        }

        /// <inheritdoc/>
        public int CountGroups()
        {
            List<Dictionary<string, object>> groups = Execute();
            return groups != null ? groups.Count : Fallback().CountGroups();
        }

        /// <inheritdoc/>
        public List<Dictionary<string, object>> ToDictionaries()
        {
            List<Dictionary<string, object>> groups = Execute();
            if (groups == null)
            {
                return Fallback().ToDictionaries();
            }

            // Same order-then-truncate as InMemoryAggregateQuery.ToDictionaries, over the same
            // comparison rules, so "top 5 regions by count" means the same thing on both paths.
            if (_ordering.Count > 0)
            {
                groups.Sort(CompareGroups);
            }

            if (_limit >= 0 && groups.Count > _limit)
            {
                groups.RemoveRange(_limit, groups.Count - _limit);
            }

            return groups;
        }

        /// <summary>
        /// Runs the grouping in the engine and applies <c>HAVING</c>. Null means the engine
        /// declined and the caller must fall back.
        /// </summary>
        List<Dictionary<string, object>> Execute()
        {
            List<Dictionary<string, object>> groups = _dataset.TryExecuteAggregate(_keys, _measures, _where);
            LastRunUsedEngine = groups != null;

            if (groups == null)
            {
                return null;
            }

            var having = PredicateEvaluator.Compile(_having);
            var kept = new List<Dictionary<string, object>>(groups.Count);

            foreach (Dictionary<string, object> group in groups)
            {
                if (having(group))
                {
                    kept.Add(group);
                }
            }

            return kept;
        }

        /// <summary>Rebuilds this query against the in-memory reference implementation.</summary>
        IAggregateQuery Fallback()
        {
            IAggregateQuery query = new InMemoryAggregateQuery(() => _dataset.EnumerateRows(), _keys, _measures)
                .Where(_where)
                .Having(_having);

            foreach ((string alias, SortDirection direction) in _ordering)
            {
                query = query.OrderBy(alias, direction);
            }

            return query.Limit(_limit);
        }

        int CompareGroups(Dictionary<string, object> left, Dictionary<string, object> right)
        {
            foreach ((string alias, SortDirection direction) in _ordering)
            {
                left.TryGetValue(alias, out object a);
                right.TryGetValue(alias, out object b);

                int comparison = ValueComparison.Compare(a, b);
                if (comparison != 0)
                {
                    return direction == SortDirection.Descending ? -comparison : comparison;
                }
            }

            return 0;
        }
    }
}
