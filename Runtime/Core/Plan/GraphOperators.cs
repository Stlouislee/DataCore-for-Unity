using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using AroAro.DataCore.Model;

namespace AroAro.DataCore.Plan
{
    /// <summary>Graph traversal, shortest path and pattern matching over a <see cref="DataGraph"/> snapshot.</summary>
    internal static class GraphOperators
    {
        private sealed class Adjacency
        {
            public readonly Dictionary<string, DataRecord> Nodes = new Dictionary<string, DataRecord>(StringComparer.Ordinal);
            public readonly Dictionary<string, List<DataRecord>> Out = new Dictionary<string, List<DataRecord>>(StringComparer.Ordinal);
            public readonly Dictionary<string, List<DataRecord>> In = new Dictionary<string, List<DataRecord>>(StringComparer.Ordinal);
            public readonly List<DataRecord> AllEdges = new List<DataRecord>();

            public Adjacency(GraphSnapshot snap, string keyField)
            {
                foreach (var n in snap.Nodes) Nodes[DataValues.ToCanonicalString(n[keyField])] = n;
                foreach (var e in snap.Edges)
                {
                    AllEdges.Add(e);
                    Add(Out, (string)e[DataGraph.EdgeFromField], e);
                    Add(In, (string)e[DataGraph.EdgeToField], e);
                }
            }

            private static void Add(Dictionary<string, List<DataRecord>> d, string k, DataRecord e)
            {
                if (!d.TryGetValue(k, out var l)) d[k] = l = new List<DataRecord>();
                l.Add(e);
            }

            /// <summary>(edge, neighbor) pairs in edge-id order.</summary>
            public IEnumerable<(DataRecord Edge, string Next)> Step(string node, EdgeDirection dir, string type)
            {
                IEnumerable<(DataRecord, string)> outs = dir != EdgeDirection.In && Out.TryGetValue(node, out var o)
                    ? o.Select(e => (e, (string)e[DataGraph.EdgeToField])) : Enumerable.Empty<(DataRecord, string)>();
                IEnumerable<(DataRecord, string)> ins = dir != EdgeDirection.Out && In.TryGetValue(node, out var i)
                    ? i.Select(e => (e, (string)e[DataGraph.EdgeFromField])) : Enumerable.Empty<(DataRecord, string)>();
                var steps = outs.Concat(ins).Where(p => type == null || (string)p.Item1[DataGraph.EdgeTypeField] == type);
                // A self-loop is both an out- and an in-edge: with Both, report it once.
                if (dir == EdgeDirection.Both) steps = steps.GroupBy(p => p.Item1.Key).Select(g => g.First());
                return steps.OrderBy(p => p.Item1.Key);
            }
        }

        private static DataGraph Graph(QueryEnvironment env, string name, string path)
        {
            if (!env.Context.Datasets.TryGet(name, out var ds)) throw new QueryValidationException($"Unknown graph '{name}'.", path);
            if (!(ds is DataGraph g)) throw new QueryValidationException($"'{name}' is not a graph.", path);
            env.DatasetsRead.Add(name);
            env.VersionsRead[name] = g.Version;
            env.Stamps["dataset:" + name] = g.Stamp;
            return g;
        }

        /// <summary>Node ids from a scalar (one id) or a list-valued expression/parameter.</summary>
        private static List<string> Ids(ScalarExpr e, QueryEnvironment env, ExprCompiler exprs, string path)
        {
            object v;
            if (e is ParameterExpr p)
            {
                // A list parameter, a context parameter or a selection's ids.
                if (env.ValidateOnly && !env.Parameters.TryGet(p.Name, out _, out _, out _) && !env.Context.Parameters.TryGet(p.Name, out _) && !env.Context.Selections.TryGet(p.Name, out _))
                    return new List<string>();
                v = env.Parameter(p.Name, path, list: true).Value;
            }
            else v = exprs.Compile(e, new Scope(Array.Empty<QueryField>()), path).Eval(null);
            if (v == null) return new List<string>();
            if (v is IEnumerable items && !(v is string))
                return items.Cast<object>().Where(x => x != null).Select(x => DataValues.ToCanonicalString(x)).ToList();
            return new List<string> { DataValues.ToCanonicalString(v) };
        }

        public static PhysicalNode Neighbors(GraphNeighborsNode n, QueryEnvironment env, ExprCompiler exprs, string path)
        {
            var g = Graph(env, n.Graph, path);
            var starts = Ids(n.Start, env, exprs, path);
            var fields = new List<QueryField>
            {
                new QueryField("node_id", DataType.String), new QueryField("depth", DataType.Int64),
                new QueryField("start_id", DataType.String), new QueryField("via_edge", DataType.String)
            };
            string key = g.NodeKeyField;
            return new GeneratorOp("graph_neighbors", fields, (e, _) =>
            {
                var adj = new Adjacency(g.Snapshot(), key);
                e.Scanned(adj.Nodes.Count + adj.AllEdges.Count);
                return n.Order == TraversalOrder.BreadthFirst ? Bfs(adj, starts, n) : Dfs(adj, starts, n);
            }, $"{n.Graph} from {starts.Count} node(s), depth {n.MinDepth}..{n.MaxDepth}, {ScalarExpr.Snake(n.Direction.ToString())}{(n.EdgeType != null ? ", type " + n.EdgeType : "")}, {ScalarExpr.Snake(n.Order.ToString())}");
        }

        private static IEnumerable<object[]> Bfs(Adjacency adj, List<string> starts, GraphNeighborsNode n)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var queue = new Queue<(string Node, int Depth, string Start, string Via)>();
            foreach (var s in starts.Where(adj.Nodes.ContainsKey).Distinct())
                if (seen.Add(s)) queue.Enqueue((s, 0, s, null));
            while (queue.Count > 0)
            {
                var (node, depth, start, via) = queue.Dequeue();
                if (depth >= n.MinDepth) yield return new object[] { node, (long)depth, start, via };
                if (depth == n.MaxDepth) continue;
                foreach (var (edge, next) in adj.Step(node, n.Direction, n.EdgeType))
                    if (seen.Add(next)) queue.Enqueue((next, depth + 1, start, (string)edge[DataGraph.EdgeIdField]));
            }
        }

        /// <summary>
        /// Depth-first order. The set of nodes and each node's <c>depth</c> are the same as
        /// breadth-first (depth = shortest distance from a start node): a node first reached by a long
        /// path is expanded again when a shorter path reaches it, so nothing within <c>max_depth</c> is
        /// missed. Nodes are listed in the order depth-first search first discovers them.
        /// </summary>
        private static IEnumerable<object[]> Dfs(Adjacency adj, List<string> starts, GraphNeighborsNode n)
        {
            var best = new Dictionary<string, (int Depth, string Start, string Via)>(StringComparer.Ordinal);
            var order = new List<string>();
            void Visit(string node, int depth, string start, string via)
            {
                if (best.TryGetValue(node, out var known) && known.Depth <= depth) return;
                if (!best.ContainsKey(node)) order.Add(node);
                best[node] = (depth, start, via);
                if (depth == n.MaxDepth) return;
                foreach (var (edge, next) in adj.Step(node, n.Direction, n.EdgeType))
                    Visit(next, depth + 1, start, (string)edge[DataGraph.EdgeIdField]);
            }
            foreach (var s in starts.Where(adj.Nodes.ContainsKey).Distinct()) Visit(s, 0, s, null);
            return order.Where(x => best[x].Depth >= n.MinDepth)
                .Select(x => new object[] { x, (long)best[x].Depth, best[x].Start, best[x].Via }).ToList();
        }

        public static PhysicalNode ShortestPath(ShortestPathNode n, QueryEnvironment env, ExprCompiler exprs, string path)
        {
            var g = Graph(env, n.Graph, path);
            var from = Ids(n.From, env, exprs, path).FirstOrDefault();
            var to = Ids(n.To, env, exprs, path).FirstOrDefault();
            DataType costType = DataType.Int64;
            if (n.WeightField != null)
            {
                if (!g.EdgeSchema.TryGetField(n.WeightField, out var wf)) throw new QueryValidationException($"Edges have no field '{n.WeightField}'.", path);
                if (!wf.Type.IsNumeric) throw new QueryValidationException($"Weight field '{n.WeightField}' must be numeric.", path);
                costType = DataType.Float64;
            }
            var fields = new List<QueryField>
            {
                new QueryField("step", DataType.Int64), new QueryField("node_id", DataType.String),
                new QueryField("edge_id", DataType.String), new QueryField("cost", costType)
            };
            string key = g.NodeKeyField;
            return new GeneratorOp("shortest_path", fields, (e, _) =>
            {
                var adj = new Adjacency(g.Snapshot(), key);
                e.Scanned(adj.Nodes.Count + adj.AllEdges.Count);
                if (from == null || to == null || !adj.Nodes.ContainsKey(from) || !adj.Nodes.ContainsKey(to)) return Array.Empty<object[]>();
                return n.WeightField == null ? Unweighted(adj, from, to, n) : Dijkstra(adj, from, to, n);
            }, $"{n.Graph} {from} → {to}{(n.WeightField != null ? " weighted by " + n.WeightField : "")}");
        }

        private static IEnumerable<object[]> Unweighted(Adjacency adj, string from, string to, ShortestPathNode n)
        {
            var prev = new Dictionary<string, (string Node, string Edge)>(StringComparer.Ordinal) { [from] = (null, null) };
            var queue = new Queue<string>();
            queue.Enqueue(from);
            while (queue.Count > 0 && !prev.ContainsKey(to))
            {
                var cur = queue.Dequeue();
                foreach (var (edge, next) in adj.Step(cur, n.Direction, n.EdgeType))
                    if (!prev.ContainsKey(next)) { prev[next] = (cur, (string)edge[DataGraph.EdgeIdField]); queue.Enqueue(next); }
            }
            if (!prev.ContainsKey(to)) return Array.Empty<object[]>();
            var path = new List<(string Node, string Edge)>();
            for (var c = to; c != null; c = prev[c].Node) path.Add((c, prev[c].Edge));
            path.Reverse();
            return path.Select((p, i) => new object[] { (long)i, p.Node, p.Edge, (long)i }).ToList();
        }

        private static IEnumerable<object[]> Dijkstra(Adjacency adj, string from, string to, ShortestPathNode n)
        {
            var dist = new Dictionary<string, double>(StringComparer.Ordinal) { [from] = 0 };
            var prev = new Dictionary<string, (string Node, string Edge)>(StringComparer.Ordinal) { [from] = (null, null) };
            var done = new HashSet<string>(StringComparer.Ordinal);
            var frontier = new SortedSet<(double D, string Node)>(Comparer<(double, string)>.Create((a, b) =>
            {
                int c = a.Item1.CompareTo(b.Item1);
                return c != 0 ? c : string.CompareOrdinal(a.Item2, b.Item2);
            })) { (0, from) };
            while (frontier.Count > 0)
            {
                var (d, cur) = frontier.Min;
                frontier.Remove(frontier.Min);
                if (!done.Add(cur)) continue;
                if (cur == to) break;
                foreach (var (edge, next) in adj.Step(cur, n.Direction, n.EdgeType))
                {
                    var w = edge[n.WeightField];
                    if (w == null) continue; // an edge without weight is not traversable
                    double wd = TypeRules.ToDouble(w);
                    if (wd < 0) throw new QueryExecutionException($"Negative weight on edge {edge[DataGraph.EdgeIdField]}; shortest path needs non-negative weights.");
                    double nd = d + wd;
                    if (!dist.TryGetValue(next, out var old) || nd < old)
                    {
                        if (dist.ContainsKey(next)) frontier.Remove((old, next));
                        dist[next] = nd;
                        prev[next] = (cur, (string)edge[DataGraph.EdgeIdField]);
                        frontier.Add((nd, next));
                    }
                }
            }
            if (!done.Contains(to)) return Array.Empty<object[]>();
            var path = new List<string>();
            for (var c = to; c != null; c = prev[c].Node) path.Add(c);
            path.Reverse();
            return path.Select((p, i) => new object[] { (long)i, p, prev[p].Edge, dist[p] }).ToList();
        }

        public static PhysicalNode Match(PatternMatchNode m, QueryEnvironment env, ExprCompiler exprs, string path)
        {
            var g = Graph(env, m.Graph, path);
            var nodeSchema = g.NodeSchema;
            var edgeSchema = g.EdgeSchema;
            var nodeScope = new Scope(nodeSchema.Fields.Select(f => new QueryField(f.Name, f.Type, null, f)).ToList());
            var edgeScope = new Scope(edgeSchema.Fields.Select(f => new QueryField(f.Name, f.Type, null, f)).ToList());
            var nodeFilters = m.Nodes.Select(n => n.Where != null ? exprs.CompilePredicate(n.Where, nodeScope, path + "/" + n.Variable) : null).ToArray();
            var edgeFilters = m.Edges.Select(e => e.Where != null ? exprs.CompilePredicate(e.Where, edgeScope, path + "/edge") : null).ToArray();

            var fields = new List<QueryField>();
            foreach (var n in m.Nodes)
                foreach (var f in nodeSchema.Fields) fields.Add(new QueryField(n.Variable + "." + f.Name, f.Type, n.Variable, f));
            foreach (var e in m.Edges.Where(x => x.Variable != null))
                foreach (var f in edgeSchema.Fields) fields.Add(new QueryField(e.Variable + "." + f.Name, f.Type, e.Variable, f));

            var vars = m.Nodes.Select(n => n.Variable).ToList();
            string key = g.NodeKeyField;
            return new GeneratorOp("match", fields, (env2, _) =>
            {
                var adj = new Adjacency(g.Snapshot(), key);
                env2.Scanned(adj.Nodes.Count + adj.AllEdges.Count);
                var candidates = m.Nodes.Select((n, i) => adj.Nodes.Values.OrderBy(r => r.Key)
                    .Where(r => nodeFilters[i] == null || nodeFilters[i].Eval(r.Values.ToArray()) is bool b && b).ToList()).ToList();
                var results = new List<object[]>();
                var bound = new DataRecord[m.Nodes.Count];
                var used = new HashSet<string>(StringComparer.Ordinal);

                IEnumerable<DataRecord[]> EdgeBindings(int ei, DataRecord[] edgesSoFar)
                {
                    if (ei == m.Edges.Count) { yield return (DataRecord[])edgesSoFar.Clone(); yield break; }
                    var pe = m.Edges[ei];
                    string a = DataValues.ToCanonicalString(bound[vars.IndexOf(pe.From)][key]);
                    string b = DataValues.ToCanonicalString(bound[vars.IndexOf(pe.To)][key]);
                    foreach (var (edge, next) in adj.Step(a, pe.Direction, pe.Type))
                    {
                        if (next != b) continue;
                        if (edgeFilters[ei] != null && !(edgeFilters[ei].Eval(edge.Values.ToArray()) is bool ok && ok)) continue;
                        edgesSoFar[ei] = edge;
                        foreach (var r in EdgeBindings(ei + 1, edgesSoFar)) yield return r;
                    }
                }

                void Bind(int i)
                {
                    env2.Tick();
                    if (i == m.Nodes.Count)
                    {
                        foreach (var edges in EdgeBindings(0, new DataRecord[m.Edges.Count]))
                        {
                            var row = new List<object>();
                            foreach (var n in bound) row.AddRange(n.Values);
                            for (int e = 0; e < m.Edges.Count; e++) if (m.Edges[e].Variable != null) row.AddRange(edges[e].Values);
                            results.Add(row.ToArray());
                        }
                        return;
                    }
                    foreach (var c in candidates[i])
                    {
                        string id = DataValues.ToCanonicalString(c[key]);
                        if (used.Contains(id)) continue;
                        // Prune early: every edge between already-bound variables must exist.
                        bound[i] = c;
                        if (!PartialOk(i)) continue;
                        used.Add(id);
                        Bind(i + 1);
                        used.Remove(id);
                    }
                    bound[i] = null;
                }

                bool PartialOk(int upTo)
                {
                    for (int ei = 0; ei < m.Edges.Count; ei++)
                    {
                        var pe = m.Edges[ei];
                        int fi = vars.IndexOf(pe.From), ti = vars.IndexOf(pe.To);
                        if (fi > upTo || ti > upTo || (fi != upTo && ti != upTo)) continue;
                        string a = DataValues.ToCanonicalString(bound[fi][key]);
                        string b = DataValues.ToCanonicalString(bound[ti][key]);
                        if (!adj.Step(a, pe.Direction, pe.Type).Any(s => s.Next == b
                                && (edgeFilters[ei] == null || edgeFilters[ei].Eval(s.Edge.Values.ToArray()) is bool ok && ok))) return false;
                    }
                    return true;
                }

                Bind(0);
                return results;
            }, $"{m.Graph} ({string.Join(", ", vars)}) with {m.Edges.Count} edge constraint(s)");
        }
    }
}
