using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using AroAro.DataCore.Ecs;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Reactive;
using NUnit.Framework;
using Unity.Entities;

namespace AroAro.DataCore.Tests
{
    using Query = AroAro.DataCore.Plan.Query;

    public struct MachineState : IComponentData
    {
        public float Temperature;
        public int Line;
        public bool Alarm;
    }

    /// <summary>CHECKLIST 9E-02…04: DataView → entities, selection ↔ tag, timings. Runs only with com.unity.entities installed.</summary>
    public sealed partial class EntitySyncTests
    {
        private World _world;
        private DataContext _ctx;
        private DataTable _machines;
        private readonly List<System.IDisposable> _syncs = new List<System.IDisposable>();

        private EntityManager Em => _world.EntityManager;

        private static EntityFieldMap<MachineState> Map() => new EntityFieldMap<MachineState>()
            .Float("temperature", (ref MachineState m, float v) => m.Temperature = v)
            .Int("line", (ref MachineState m, int v) => m.Line = v)
            .Bool("alarm", (ref MachineState m, bool v) => m.Alarm = v);

        private static Dictionary<string, object> Row(long id, double t, int line, bool alarm = false)
            => new Dictionary<string, object> { ["id"] = id, ["temperature"] = t, ["line"] = line, ["alarm"] = alarm };

        [SetUp]
        public void SetUp()
        {
            _world = new World("datacore-ecs-test");
            _ctx = DataContext.Create();
            _machines = _ctx.Datasets.CreateTable("machines", Schema.Builder()
                .Add(new Field("id", DataType.Int64, false)).Add("temperature", DataType.Float64)
                .Add("line", DataType.Int32).Add("alarm", DataType.Bool).PrimaryKey("id").Build());
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var s in _syncs) s.Dispose();
            _syncs.Clear();
            _ctx.Dispose();
            _world.Dispose();
        }

        private DataViewEntitySync<MachineState> Sync(PlanNode plan, EntitySyncOptions options = null, string name = "v")
        {
            var view = _ctx.Views.Define(name, plan);
            var s = new DataViewEntitySync<MachineState>(_world, _ctx, view, "id", Map(), options);
            _syncs.Add(s);
            return s;
        }

        private MachineState Value(DataViewEntitySync<MachineState> s, long id)
        {
            Assert.IsTrue(s.TryGetEntity(id, out var e), "no entity for " + id);
            return Em.GetComponentData<MachineState>(e);
        }

        private void Fill(int n) => _machines.InsertMany(Enumerable.Range(1, n).Select(i => (IDictionary<string, object>)Row(i, 20.0 + i % 50, i % 4, i % 10 == 0)));

        // ── 9E-02 ──────────────────────────────────────────────────

        [Test]
        public void InitialSync_OneEntityPerRow_WithMappedFields()
        {
            Fill(10);
            var s = Sync(Query.From("machines").Where("line", CompareOp.NotEqual, 0).Plan);
            Assert.IsTrue(s.FollowsChangeSets);
            var st = s.Update();
            Assert.AreEqual(EntitySyncMode.Full, st.Mode);
            Assert.AreEqual(8, st.Created);
            Assert.AreEqual(8, s.Count);
            Assert.IsFalse(s.TryGetEntity(4L, out _), "filtered row has no entity");
            var m = Value(s, 3);
            Assert.AreEqual(23f, m.Temperature);
            Assert.AreEqual(3, m.Line);
            Assert.IsFalse(m.Alarm);
            Assert.IsTrue(Value(s, 10).Alarm);
            Assert.IsTrue(s.TryGetEntity(3L, out var e) && s.TryGetKey(e, out var k) && (long)k == 3);
            Assert.AreEqual(EntitySyncMode.None, s.Update().Mode, "nothing changed");
        }

        [Test]
        public void Update_FromChangeSets_TouchesOnlyChangedRows_EntitiesStable()
        {
            Fill(10);
            var s = Sync(Query.From("machines").Where("line", CompareOp.NotEqual, 0).Plan);
            s.Update();
            s.TryGetEntity(3L, out var e3);
            s.TryGetEntity(5L, out var e5);
            var before5 = Value(s, 5);

            _machines.Patch(3L, new Dictionary<string, object> { ["temperature"] = 99.0 });
            _machines.Patch(6L, new Dictionary<string, object> { ["line"] = 2 });   // field value unchanged for the component? line 6%4=2 → 2: no-op write
            var st = s.Update();
            Assert.AreEqual(EntitySyncMode.ChangeSet, st.Mode);
            Assert.AreEqual(0, st.Created);
            Assert.AreEqual(0, st.Destroyed);
            Assert.AreEqual(1, st.Updated, "an unchanged component value is not written");
            Assert.LessOrEqual(st.RowsExamined, 4);
            Assert.AreEqual(99f, Value(s, 3).Temperature);
            Assert.IsTrue(s.TryGetEntity(3L, out var again) && again == e3, "same entity for the same key");
            Assert.AreEqual(before5.Temperature, Value(s, 5).Temperature);
            Assert.IsTrue(s.TryGetEntity(5L, out var again5) && again5 == e5);
        }

        [Test]
        public void Delete_And_FilterExit_DestroyEntities_Insert_And_FilterEntry_CreateThem()
        {
            Fill(10);
            var s = Sync(Query.From("machines").Where("line", CompareOp.NotEqual, 0).Plan);
            s.Update();
            s.TryGetEntity(1L, out var e1);
            s.TryGetEntity(2L, out var e2);

            _machines.Delete(1L);
            _machines.Patch(2L, new Dictionary<string, object> { ["line"] = 0 });   // leaves the filter
            _machines.Insert(Row(11, 70, 3));
            _machines.Patch(4L, new Dictionary<string, object> { ["line"] = 1 });   // enters the filter
            var st = s.Update();
            Assert.AreEqual(EntitySyncMode.ChangeSet, st.Mode);
            Assert.AreEqual(2, st.Destroyed);
            Assert.AreEqual(2, st.Created);
            Assert.IsFalse(Em.Exists(e1));
            Assert.IsFalse(Em.Exists(e2));
            Assert.IsFalse(s.TryGetEntity(1L, out _));
            Assert.IsFalse(s.TryGetEntity(2L, out _));
            Assert.AreEqual(70f, Value(s, 11).Temperature);
            Assert.AreEqual(1, Value(s, 4).Line);
            Assert.AreEqual(_ctx.Views["v"].Result.Count, s.Count);
        }

        [Test]
        public void ComputedKey_UsesResultComparison()
        {
            Fill(10);
            // the entity key is computed (id + 1000): not the table's key passed through, so no change-set mode
            var plan = Query.From("machines")
                .Where(new BinaryExpr(BinaryOperator.Less, new ColumnExpr("temperature"), new LiteralExpr(29.0)))
                .Select(new NamedExpr("id", new BinaryExpr(BinaryOperator.Add, new ColumnExpr("id"), new LiteralExpr(1000L))),
                        new NamedExpr("temperature", new BinaryExpr(BinaryOperator.Multiply, new ColumnExpr("temperature"), new LiteralExpr(2.0))),
                        "line", "alarm").Plan;
            var s = Sync(plan);
            Assert.IsFalse(s.FollowsChangeSets);
            Assert.AreEqual(8, s.Update().Created);   // temperatures 21…28
            Assert.AreEqual(42f, Value(s, 1001).Temperature);

            _machines.Patch(1L, new Dictionary<string, object> { ["temperature"] = 50.0 });   // leaves the filter
            _machines.Patch(2L, new Dictionary<string, object> { ["temperature"] = 10.0 });
            var st = s.Update();
            Assert.AreEqual(EntitySyncMode.Full, st.Mode);
            Assert.AreEqual(1, st.Destroyed);
            Assert.AreEqual(1, st.Updated);
            Assert.IsFalse(s.TryGetEntity(1001L, out _));
            Assert.AreEqual(20f, Value(s, 1002).Temperature);
            Assert.AreEqual(_ctx.Views["v"].Result.Count, s.Count);
        }

        [Test]
        public void NonRowLocalView_ComparesResultsByKey()
        {
            Fill(20);
            var s = Sync(Query.From("machines").OrderByDescending("temperature").Limit(3).Plan);
            Assert.IsFalse(s.FollowsChangeSets);
            Assert.AreEqual(3, s.Update().Created);
            var top = s.Entities.Select(kv => (long)kv.Key).OrderBy(x => x).ToList();
            CollectionAssert.AreEqual(new long[] { 18, 19, 20 }, top);   // temperature 20 + i

            _machines.Patch(1L, new Dictionary<string, object> { ["temperature"] = 100.0 });   // enters the top 3, 18 leaves
            _machines.Patch(19L, new Dictionary<string, object> { ["alarm"] = true });
            var st = s.Update();
            Assert.AreEqual(EntitySyncMode.Full, st.Mode);
            Assert.AreEqual(1, st.Created);
            Assert.AreEqual(1, st.Destroyed);
            Assert.AreEqual(1, st.Updated, "only 19's value changed; 20 is not rewritten");
            Assert.IsFalse(s.TryGetEntity(18L, out _));
            Assert.AreEqual(100f, Value(s, 1).Temperature);
            Assert.IsTrue(Value(s, 19).Alarm);
        }

        [Test]
        public void ChangeSetsDisabled_FullComparisonGivesSameEntities()
        {
            Fill(10);
            var s = Sync(Query.From("machines").Plan, new EntitySyncOptions { UseChangeSets = false });
            Assert.IsFalse(s.FollowsChangeSets);
            s.Update();
            _machines.Patch(3L, new Dictionary<string, object> { ["temperature"] = 5.0 });
            _machines.Delete(4L);
            var st = s.Update();
            Assert.AreEqual(EntitySyncMode.Full, st.Mode);
            Assert.AreEqual(1, st.Updated);
            Assert.AreEqual(1, st.Destroyed);
            Assert.AreEqual(5f, Value(s, 3).Temperature);
            Assert.AreEqual(9, s.Count);
        }

        [Test]
        public void Dispose_DestroysEntities_ExtraComponentsAdded()
        {
            Fill(5);
            var view = _ctx.Views.Define("v", Query.From("machines").Plan);
            int feeds = _ctx.Changes.SubscriberCount;
            var s = new DataViewEntitySync<MachineState>(_world, _ctx, view, "id", Map(),
                new EntitySyncOptions { ExtraComponents = new[] { ComponentType.ReadWrite<DataSelected>() } });
            s.Update();
            s.TryGetEntity(1L, out var e);
            Assert.IsTrue(Em.HasComponent<DataSelected>(e));
            s.Dispose();
            Assert.IsFalse(Em.Exists(e));
            Assert.AreEqual(feeds, _ctx.Changes.SubscriberCount, "change feed subscription ended");
        }

        // ── 9E-03 ──────────────────────────────────────────────────

        private (DataViewEntitySync<MachineState> Sync, EntitySelectionSync<DataSelected> Sel, DataSelection Selection) WithSelection()
        {
            Fill(10);
            var s = Sync(Query.From("machines").Plan);
            s.Update();
            var selection = _ctx.Selections.Create("picked");
            var sel = new EntitySelectionSync<DataSelected>(s, selection);
            _syncs.Add(sel);
            return (s, sel, selection);
        }

        private List<long> Tagged(DataViewEntitySync<MachineState> s)
            => s.Entities.Where(kv => Em.HasComponent<DataSelected>(kv.Value)).Select(kv => (long)kv.Key).OrderBy(x => x).ToList();

        [Test]
        public void SelectionToEntities_TagsSelectedRows()
        {
            var (s, sel, selection) = WithSelection();
            sel.Update();
            CollectionAssert.IsEmpty(Tagged(s));
            selection.SetIds(3L, 5L);
            sel.Update();
            CollectionAssert.AreEqual(new long[] { 3, 5 }, Tagged(s));
            selection.SetIds(5L, 7L);
            sel.Update();
            CollectionAssert.AreEqual(new long[] { 5, 7 }, Tagged(s));
            selection.SetPredicate(new BinaryExpr(BinaryOperator.GreaterOrEqual, new ColumnExpr("temperature"), new LiteralExpr(29.0)));
            sel.Update();
            CollectionAssert.AreEqual(new long[] { 9, 10 }, Tagged(s));
            selection.Clear();
            sel.Update();
            CollectionAssert.IsEmpty(Tagged(s));
        }

        [Test]
        public void EntitiesToSelection_NoFeedbackLoop()
        {
            var (s, sel, selection) = WithSelection();
            selection.SetIds(3L, 99L);   // 99 has no entity: kept when the entities change the selection
            sel.Update();
            int tagWrites = sel.TagWrites;

            s.TryGetEntity(6L, out var e6);
            s.TryGetEntity(3L, out var e3);
            Em.AddComponent<DataSelected>(e6);
            Em.RemoveComponent<DataSelected>(e3);
            sel.Update();
            CollectionAssert.AreEquivalent(new object[] { 6L, 99L }, selection.Ids.ToList());
            Assert.AreEqual(1, sel.SelectionWrites);
            Assert.AreEqual("ecs:v", selection.History.Last().Source);
            Assert.AreEqual(tagWrites, sel.TagWrites, "the selection change made by the sync is not applied back to the tags");

            long version = selection.Version;
            for (int i = 0; i < 3; i++) sel.Update();
            Assert.AreEqual(version, selection.Version, "no feedback loop");
            Assert.AreEqual(1, sel.SelectionWrites);
            Assert.AreEqual(tagWrites, sel.TagWrites);
            CollectionAssert.AreEqual(new long[] { 6 }, Tagged(s));
        }

        [Test]
        public void NewEntityOfSelectedRow_IsTagged_DestroyedOneDoesNotChangeSelection()
        {
            var (s, sel, selection) = WithSelection();
            selection.SetIds(3L, 42L);
            sel.Update();
            _machines.Insert(Row(42, 30, 1));
            _machines.Delete(3L);
            s.Update();
            long version = selection.Version;
            sel.Update();
            CollectionAssert.AreEqual(new long[] { 42 }, Tagged(s));
            Assert.AreEqual(version, selection.Version, "a destroyed entity is not an un-selection");
        }

        // ── 9E-04 timings ──────────────────────────────────────────

        [Test]
        public void Timing_100kInitialSync_vs_1PercentIncremental()
        {
            const int n = 100_000, changed = n / 100;
            Fill(n);
            var view = _ctx.Views.Define("v", Query.From("machines").Plan);
            var computeWatch = Stopwatch.StartNew();
            var unused = view.Result;   // the view's own computation is not the sync's cost
            computeWatch.Stop();

            // best of 3 rounds, each with a fresh sync: initial sync, a 10-row warm-up (JIT), then 1%
            EntitySyncStats bestInitial = default, bestIncremental = default;
            for (int round = 0; round < 3; round++)
            {
                var s = new DataViewEntitySync<MachineState>(_world, _ctx, view, "id", Map());
                try
                {
                    var initial = s.Update();
                    Assert.AreEqual(EntitySyncMode.Full, initial.Mode);
                    Assert.AreEqual(n, initial.Created);

                    _machines.PatchMany(Enumerable.Range(1, 10).Select(i => ((object)(long)(i * 7 + 1),
                        (IDictionary<string, object>)new Dictionary<string, object> { ["temperature"] = 500.0 + i + round })));
                    Assert.AreEqual(EntitySyncMode.ChangeSet, s.Update().Mode);

                    double baseT = 1000.0 * (round + 1);
                    _machines.PatchMany(Enumerable.Range(1, changed).Select(i => ((object)(long)(i * 100),
                        (IDictionary<string, object>)new Dictionary<string, object> { ["temperature"] = baseT + i })));
                    var incremental = s.Update();
                    Assert.AreEqual(EntitySyncMode.ChangeSet, incremental.Mode);
                    Assert.AreEqual(changed, incremental.Updated);
                    Assert.AreEqual(0, incremental.Created + incremental.Destroyed);
                    Assert.AreEqual((float)(baseT + 1), Value(s, 100).Temperature);
                    Assert.AreEqual((float)(baseT + changed), Value(s, n).Temperature);
                    TestContext.Progress.WriteLine($"round {round}: initial {initial}; 1% {incremental}");

                    if (round == 0 || initial.Elapsed < bestInitial.Elapsed) bestInitial = initial;
                    if (round == 0 || incremental.Elapsed < bestIncremental.Elapsed) bestIncremental = incremental;
                }
                finally { s.Dispose(); }
            }

            // the same 1% through a full comparison, for reference
            var full = Sync(Query.From("machines").Plan, new EntitySyncOptions { UseChangeSets = false }, "w");
            full.Update();
            _machines.PatchMany(Enumerable.Range(1, changed).Select(i => ((object)(long)(i * 100),
                (IDictionary<string, object>)new Dictionary<string, object> { ["temperature"] = 9000.0 + i })));
            var fullDiff = full.Update();
            Assert.AreEqual(changed, fullDiff.Updated);

            var report = $"ECS sync timings (best of 3): view compute {computeWatch.Elapsed.TotalMilliseconds:0.##} ms; initial {bestInitial}; " +
                         $"1% via change sets {bestIncremental}; 1% via full key comparison {fullDiff}";
            TestContext.Progress.WriteLine(report);
            UnityEngine.Debug.Log(report);
            Assert.Less(bestIncremental.Elapsed.TotalMilliseconds * 5, bestInitial.Elapsed.TotalMilliseconds,
                "a 1% incremental update costs well under a fifth of the initial sync");
        }
    }
}
