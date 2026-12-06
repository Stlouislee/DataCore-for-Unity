using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AroAro.DataCore.Connectivity;
using AroAro.DataCore.Model;
using Unity.Collections;

namespace AroAro.DataCore.UnityIntegration
{
    /// <summary>
    /// NativeArrays as a source (SPEC §6 In-memory: NativeArray): columns of floats or ints (e.g.
    /// from Jobs/ECS), read when queried. The arrays must stay allocated while the source is used.
    /// </summary>
    public sealed class NativeArrayConnector : DataConnectorBase
    {
        private readonly Dictionary<string, List<(string Name, Func<int> Length, Func<int, object> Get, DataType Type)>> _sets
            = new Dictionary<string, List<(string, Func<int>, Func<int, object>, DataType)>>(StringComparer.Ordinal);

        public NativeArrayConnector Column(string dataset, string field, NativeArray<float> values) => Add(dataset, field, () => values.Length, i => (double)values[i], DataType.Float64);
        public NativeArrayConnector Column(string dataset, string field, NativeArray<int> values) => Add(dataset, field, () => values.Length, i => values[i], DataType.Int32);
        public NativeArrayConnector Column(string dataset, string field, NativeArray<double> values) => Add(dataset, field, () => values.Length, i => values[i], DataType.Float64);

        private NativeArrayConnector Add(string dataset, string field, Func<int> length, Func<int, object> get, DataType type)
        {
            if (!_sets.TryGetValue(dataset, out var cols)) _sets[dataset] = cols = new List<(string, Func<int>, Func<int, object>, DataType)>();
            cols.Add((field, length, get, type));
            return this;
        }

        public override ConnectorDescriptor Describe() => new ConnectorDescriptor { Name = "native-arrays", Description = "Unity NativeArrays", Capabilities = ConnectorCapabilities.Read };
        public override Task<IReadOnlyList<DatasetDescriptor>> DiscoverAsync(CancellationToken ct) => Task.FromResult((IReadOnlyList<DatasetDescriptor>)_sets.Keys.Select(k => new DatasetDescriptor(new DatasetRef(k))).ToList());

        private List<(string Name, Func<int> Length, Func<int, object> Get, DataType Type)> Get(DatasetRef d)
            => _sets.TryGetValue(d.Path, out var c) ? c : throw new ResourceNotFoundException("native array set", d.Path);

        private static Schema SchemaOf(List<(string Name, Func<int> Length, Func<int, object> Get, DataType Type)> cols)
        {
            var b = Schema.Builder();
            foreach (var c in cols) b.Add(c.Name, c.Type);
            return b.Build();
        }

        public override Task<Schema> GetSchemaAsync(DatasetRef d, CancellationToken ct) => Task.FromResult(SchemaOf(Get(d)));

        public override Task<DataResult> ReadAsync(ReadRequest r, CancellationToken ct)
        {
            var cols = Get(r.Dataset);
            int n = cols.Count == 0 ? 0 : cols.Min(c => c.Length());
            if (r.Limit.HasValue) n = (int)Math.Min(n, r.Limit.Value);
            var rows = new List<object[]>(n);
            for (int i = 0; i < n; i++) rows.Add(cols.Select(c => c.Get(i)).ToArray());
            return Task.FromResult(new DataResult(SchemaOf(cols), rows));
        }
    }
}
