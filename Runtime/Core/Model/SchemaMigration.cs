using System;
using System.Collections.Generic;
using System.Linq;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Serialization;

namespace AroAro.DataCore.Model
{
    /// <summary>
    /// An explicit schema migration (SPEC §5.3 Schema 迁移): ordered steps — rename, add, drop,
    /// convert, compute — applied to the schema and every record in one atomic change. Unlike
    /// <see cref="DataTable.AlterSchema"/>, it may change types lossily and derive new fields,
    /// because each conversion is stated. Migrations without code are serializable, so projects
    /// and devices can share them; applied migrations are recorded on the dataset.
    /// </summary>
    public sealed class SchemaMigration
    {
        internal abstract class Step
        {
            public abstract JsonNode ToJson();
        }

        internal sealed class RenameStep : Step { public string From, To; public override JsonNode ToJson() => JsonNode.Object().Set("op", "rename").Set("from", From).Set("to", To); }
        internal sealed class DropStep : Step { public string Field; public override JsonNode ToJson() => JsonNode.Object().Set("op", "drop").Set("field", Field); }
        internal sealed class AddStep : Step { public Field Field; public override JsonNode ToJson() => JsonNode.Object().Set("op", "add").Set("field", Field.ToJson()); }
        internal sealed class ConvertStep : Step
        {
            public string Field; public DataType To; public Func<object, object> Convert;
            public override JsonNode ToJson() => Convert != null ? throw new InvalidOperationException($"The conversion of '{Field}' is code and cannot be serialized.")
                : JsonNode.Object().Set("op", "convert").Set("field", new Field(Field, To).ToJson());
        }
        internal sealed class ComputeStep : Step
        {
            public Field Field; public ScalarExpr Expression;
            public override JsonNode ToJson() => JsonNode.Object().Set("op", "compute").Set("field", Field.ToJson()).Set("expression", Expression.ToJson());
        }

        internal readonly List<Step> Steps = new List<Step>();

        public SchemaMigration(string name, string description = null)
        {
            Name = string.IsNullOrEmpty(name) ? throw new ArgumentException("A migration needs a name.", nameof(name)) : name;
            Description = description;
        }

        public string Name { get; }
        public string Description { get; }

        public SchemaMigration Rename(string from, string to) { Steps.Add(new RenameStep { From = from, To = to }); return this; }
        public SchemaMigration Drop(string field) { Steps.Add(new DropStep { Field = field }); return this; }

        /// <summary>Adds a field; existing records get its default (see <see cref="Field.WithDefault"/>) or null.</summary>
        public SchemaMigration Add(Field field) { Steps.Add(new AddStep { Field = field ?? throw new ArgumentNullException(nameof(field)) }); return this; }

        /// <summary>Changes a field's type. Without <paramref name="convert"/> values are cast through their text form; a value that does not convert fails the migration.</summary>
        public SchemaMigration Convert(string field, DataType to, Func<object, object> convert = null) { Steps.Add(new ConvertStep { Field = field, To = to, Convert = convert }); return this; }

        /// <summary>Adds a field computed from the record (an IR expression over the fields as they are at this step).</summary>
        public SchemaMigration Compute(Field field, ScalarExpr expression) { Steps.Add(new ComputeStep { Field = field, Expression = expression }); return this; }

        public JsonNode ToJson() => JsonNode.Object().Set("name", Name).SetIf("description", Description).Set("steps", JsonNode.Array(Steps.Select(s => s.ToJson())));

        public static SchemaMigration FromJson(JsonNode n, TypeResolver types = null)
        {
            var m = new SchemaMigration(n.Required("name").AsString(), n.GetString("description"));
            foreach (var s in n.Required("steps").Items)
                switch (s.Required("op").AsString())
                {
                    case "rename": m.Rename(s.Required("from").AsString(), s.Required("to").AsString()); break;
                    case "drop": m.Drop(s.Required("field").AsString()); break;
                    case "add": m.Add(Field.FromJson(s.Required("field"), types)); break;
                    case "convert": var f = Field.FromJson(s.Required("field"), types); m.Convert(f.Name, f.Type); break;
                    case "compute": m.Compute(Field.FromJson(s.Required("field"), types), ScalarExpr.FromJson(s.Required("expression"))); break;
                    default: throw new FormatException($"Unknown migration step '{s.GetString("op")}'.");
                }
            return m;
        }

        /// <summary>The schema and per-record transformation the steps describe, starting from <paramref name="old"/>.</summary>
        internal (Schema Schema, Func<IReadOnlyDictionary<string, object>, Dictionary<string, object>> Transform) Plan(DataContext ctx, string dataset, Schema old)
        {
            var fields = old.Fields.ToList();
            var key = old.PrimaryKey.ToList();
            var transforms = new List<Action<Dictionary<string, object>>>();
            int Index(string name) => fields.FindIndex(f => f.Name == name) is int i && i >= 0 ? i : throw new ConstraintViolationException(dataset, name, $"no field '{name}' at this step of migration '{Name}'.");
            foreach (var step in Steps)
            {
                switch (step)
                {
                    case RenameStep r:
                        {
                            int i = Index(r.From);
                            if (fields.Any(f => f.Name == r.To)) throw new ConstraintViolationException(dataset, r.To, "a field with that name already exists.");
                            fields[i] = Field.FromJson(fields[i].ToJson(ctx.Types).Set("name", r.To), ctx.Types);
                            key = key.Select(k => k == r.From ? r.To : k).ToList();
                            transforms.Add(d => { if (d.TryGetValue(r.From, out var v)) { d.Remove(r.From); d[r.To] = v; } });
                            break;
                        }
                    case DropStep d:
                        {
                            if (key.Contains(d.Field)) throw new ConstraintViolationException(dataset, d.Field, "a key field cannot be dropped.");
                            fields.RemoveAt(Index(d.Field));
                            transforms.Add(x => x.Remove(d.Field));
                            break;
                        }
                    case AddStep a:
                        {
                            if (fields.Any(f => f.Name == a.Field.Name)) throw new ConstraintViolationException(dataset, a.Field.Name, "a field with that name already exists.");
                            fields.Add(a.Field);
                            transforms.Add(x => x[a.Field.Name] = a.Field.HasDefault ? a.Field.DefaultValue : null);
                            break;
                        }
                    case ConvertStep c:
                        {
                            int i = Index(c.Field);
                            if (key.Contains(c.Field)) throw new ConstraintViolationException(dataset, c.Field, "a key field cannot change type (record identities would change).");
                            fields[i] = fields[i].WithType(c.To);
                            var to = c.To;
                            transforms.Add(x =>
                            {
                                if (!x.TryGetValue(c.Field, out var v) || v == null) return;
                                try { x[c.Field] = c.Convert != null ? DataValues.Normalize(c.Convert(v), to, ctx.Types) : DataValues.Cast(DataValues.ToCanonicalString(v), to); }
                                catch (Exception ex) when (!(ex is ConstraintViolationException))
                                {
                                    throw new ConstraintViolationException(dataset, c.Field, $"value '{DataValues.ToCanonicalString(v)}' cannot become {to}: {ex.Message}");
                                }
                            });
                            break;
                        }
                    case ComputeStep cs:
                        {
                            if (fields.Any(f => f.Name == cs.Field.Name)) throw new ConstraintViolationException(dataset, cs.Field.Name, "a field with that name already exists.");
                            var snapshot = fields.ToList();
                            var env = new QueryEnvironment(ctx, ParameterValues.None, new QueryOptions(), ctx.Queries.Functions, ctx.Queries);
                            var compiled = new ExprCompiler(env).Compile(cs.Expression, new Scope(snapshot.Select(f => new QueryField(f.Name, f.Type, null, f)).ToList()), "migration");
                            fields.Add(cs.Field);
                            var type = cs.Field.Type;
                            transforms.Add(x =>
                            {
                                var row = snapshot.Select(f => x.TryGetValue(f.Name, out var v) ? v : null).ToArray();
                                x[cs.Field.Name] = DataValues.Normalize(compiled.Eval(row), type, ctx.Types);
                            });
                            break;
                        }
                }
            }
            var b = Schema.Builder();
            foreach (var f in fields) b.Add(f);
            if (key.Count > 0) b.PrimaryKey(key.ToArray());
            // Foreign keys follow renamed fields; a foreign key over a dropped field cannot be kept.
            var renames = Steps.OfType<RenameStep>().ToList();
            string Renamed(string f) { foreach (var r in renames) if (f == r.From) f = r.To; return f; }
            foreach (var fk in old.ForeignKeys)
            {
                var mapped = fk.Fields.Select(Renamed).ToList();
                if (mapped.All(f => fields.Any(x => x.Name == f))) b.ForeignKey(new ForeignKey(mapped, fk.ReferencedDataset, fk.ReferencedFields));
                else throw new ConstraintViolationException(dataset, string.Join(",", fk.Fields), $"migration '{Name}' removes a field of the foreign key to '{fk.ReferencedDataset}'; drop the foreign key explicitly first.");
            }
            var schema = b.Build().WithVersion(old.Version + 1);
            return (schema, input =>
            {
                var d = new Dictionary<string, object>(input, StringComparer.Ordinal);
                foreach (var t in transforms) t(d);
                return d;
            });
        }
    }
}
