using System.Collections.Generic;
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

    /// <summary>Regression tests for the review of PR #182 (one per finding).</summary>
    public sealed partial class EntitySyncTests
    {
        // 1 — a scan of a view (or named query, source, graph) emits no change sets under that name
        [Test]
        public void ViewOverView_IsNotChangeSetDriven_AndStillUpdates()
        {
            Fill(10);
            _ctx.Views.Define("base", Query.From("machines").Plan);
            var s = Sync(Query.From("base").Where("line", CompareOp.NotEqual, 0).Plan);
            Assert.IsFalse(s.FollowsChangeSets);
            s.Update();
            Assert.AreEqual(23f, Value(s, 3).Temperature);
            _machines.Patch(3L, new Dictionary<string, object> { ["temperature"] = 77.0 });
            var st = s.Update();
            Assert.AreEqual(EntitySyncMode.Full, st.Mode);
            Assert.AreEqual(77f, Value(s, 3).Temperature);
        }

        // 2 — a selected row whose entity is re-created in one update stays selected
        [Test]
        public void SelectedRowRecreatedInOneUpdate_StaysSelected()
        {
            var (s, sel, selection) = WithSelection();
            selection.SetIds(3L, 4L);
            sel.Update();
            long version = selection.Version;
            s.TryGetEntity(3L, out var old3);

            _machines.Delete(3L);
            _machines.Insert(Row(3, 33, 3));   // deleted and re-inserted
            s.Update();
            s.TryGetEntity(4L, out var old4);
            Em.DestroyEntity(old4);            // destroyed outside the sync …
            s.Resync();
            s.Update();                        // … and re-created
            Assert.IsTrue(s.TryGetEntity(3L, out var new3) && new3 != old3);
            Assert.IsTrue(s.TryGetEntity(4L, out var new4) && new4 != old4);

            sel.Update();
            Assert.AreEqual(version, selection.Version, "a re-created entity is not an un-selection");
            CollectionAssert.AreEquivalent(new object[] { 3L, 4L }, selection.Ids.ToList());
            CollectionAssert.AreEqual(new long[] { 3, 4 }, Tagged(s), "the new entities are tagged");
        }

        [Test]
        public void SelectedRowLeavingAndReenteringFilter_StaysSelected()
        {
            Fill(10);
            var s = Sync(Query.From("machines").Where("line", CompareOp.NotEqual, 0).Plan);
            s.Update();
            var selection = _ctx.Selections.Create("picked");
            var sel = new EntitySelectionSync<DataSelected>(s, selection);
            _syncs.Add(sel);
            selection.SetIds(3L);
            sel.Update();
            _machines.Patch(3L, new Dictionary<string, object> { ["line"] = 0 });
            _machines.Patch(3L, new Dictionary<string, object> { ["line"] = 3 });
            var st = s.Update();
            Assert.AreEqual(1, st.Destroyed);
            Assert.AreEqual(1, st.Created);
            sel.Update();
            CollectionAssert.AreEquivalent(new object[] { 3L }, selection.Ids.ToList());
            CollectionAssert.AreEqual(new long[] { 3 }, Tagged(s));
        }

        // 3 — an older result (manual view, or a subscribed view still recomputing) is never applied
        [Test]
        public void StaleResult_IsNotApplied_WaitsForNewer()
        {
            Fill(10);
            var view = _ctx.Views.Define("v", Query.From("machines").Plan, RefreshPolicy.Manual);
            var s = new DataViewEntitySync<MachineState>(_world, _ctx, view, "id", Map());
            _syncs.Add(s);
            s.Update();
            _machines.Patch(3L, new Dictionary<string, object> { ["temperature"] = 90.0 });
            Assert.AreEqual(EntitySyncMode.ChangeSet, s.Update().Mode);
            Assert.AreEqual(90f, Value(s, 3).Temperature);
            s.TryGetEntity(3L, out var e3);

            s.Resync();   // the manual view still holds its first result (temperature 23)
            var st = s.Update();
            Assert.AreEqual(EntitySyncMode.None, st.Mode, "an older result is not applied");
            Assert.AreEqual(90f, Value(s, 3).Temperature, "entities do not go back to older data");
            Assert.AreEqual(EntitySyncMode.None, s.Update().Mode, "still waiting");

            Assert.IsTrue(view.Refresh().Wait(10000));
            st = s.Update();
            Assert.AreEqual(EntitySyncMode.Full, st.Mode);
            Assert.AreEqual(0, st.Created + st.Destroyed, "no entity churn");
            Assert.IsTrue(s.TryGetEntity(3L, out var again) && again == e3);
            Assert.AreEqual(90f, Value(s, 3).Temperature);
        }

        // 4 — entities destroyed outside the sync, or stripped of the component, are re-created
        [Test]
        public void EntitiesDestroyedOrStrippedOutside_AreRecreated()
        {
            Fill(10);
            var s = Sync(Query.From("machines").Plan);
            s.Update();
            s.TryGetEntity(3L, out var e3);
            s.TryGetEntity(4L, out var e4);
            Em.DestroyEntity(e3);
            Em.RemoveComponent<MachineState>(e4);

            _machines.Patch(3L, new Dictionary<string, object> { ["temperature"] = 60.0 });
            _machines.Patch(4L, new Dictionary<string, object> { ["temperature"] = 61.0 });
            var st = s.Update();   // playback would throw if the dead entity were written
            Assert.AreEqual(EntitySyncMode.ChangeSet, st.Mode);
            Assert.AreEqual(2, st.Created);
            Assert.AreEqual(60f, Value(s, 3).Temperature);
            Assert.AreEqual(61f, Value(s, 4).Temperature);
            Assert.IsTrue(s.TryGetEntity(3L, out var n3) && n3 != e3);

            // rows nobody touched are checked by the next full comparison; deleting a row whose entity is gone does not throw
            s.TryGetEntity(5L, out var e5);
            Em.DestroyEntity(e5);
            s.TryGetEntity(6L, out var e6);
            Em.DestroyEntity(e6);
            _machines.Delete(6L);
            Assert.AreEqual(1, s.Update().Destroyed);
            s.Resync();
            st = s.Update();
            Assert.AreEqual(1, st.Created);
            Assert.AreEqual(25f, Value(s, 5).Temperature);
            Assert.AreEqual(9, s.Count);
        }

        // 5 — the change-set queue is capped
        [Test]
        public void PendingChangeSets_AreCapped_ThenFullComparison()
        {
            Fill(10);
            var s = Sync(Query.From("machines").Plan, new EntitySyncOptions { MaxPendingChangeSets = 3 });
            s.Update();
            for (int i = 1; i <= 6; i++) _machines.Patch((long)i, new Dictionary<string, object> { ["temperature"] = 100.0 + i });
            var st = s.Update();
            Assert.AreEqual(EntitySyncMode.Full, st.Mode, "past the cap the queue is dropped for a full comparison");
            Assert.AreEqual(6, st.Updated);
            for (int i = 1; i <= 6; i++) Assert.AreEqual(100f + i, Value(s, i).Temperature);
            _machines.Patch(7L, new Dictionary<string, object> { ["temperature"] = 7.0 });
            Assert.AreEqual(EntitySyncMode.ChangeSet, s.Update().Mode, "back to change sets afterwards");
        }

        // 6 — an exception mid-update leaves no Entity.Null placeholder
        [Test]
        public void ExceptionDuringUpdate_LeavesNoPlaceholder_AndRecovers()
        {
            Fill(5);
            var map = new EntityFieldMap<MachineState>()
                .Float("temperature", (ref MachineState m, float v) => { if (v < 0) throw new System.InvalidOperationException("negative"); m.Temperature = v; });
            var s = new DataViewEntitySync<MachineState>(_world, _ctx, _ctx.Views.Define("v", Query.From("machines").Plan), "id", map);
            _syncs.Add(s);
            s.Update();
            _machines.Insert(Row(6, -1, 1));
            Assert.Throws<System.InvalidOperationException>(() => s.Update());
            Assert.IsFalse(s.TryGetEntity(6L, out _), "no placeholder for a key that was never created");
            Assert.AreEqual(5, s.Count);

            _machines.Patch(6L, new Dictionary<string, object> { ["temperature"] = 6.0 });
            var st = s.Update();
            Assert.AreEqual(EntitySyncMode.Full, st.Mode);
            Assert.AreEqual(6f, Value(s, 6).Temperature);
            Assert.AreEqual(6, s.Count);
        }

        // 7, 10 — change-set mode only for a unique key over a table, with row-only, deterministic expressions
        [Test]
        public void ChangeSetMode_OnlyForUniqueTableKey_AndRowOnlyExpressions()
        {
            Fill(10);
            Assert.IsTrue(Sync(Query.From("machines").Plan, name: "a").FollowsChangeSets);
            var byLine = new DataViewEntitySync<MachineState>(_world, _ctx, _ctx.Views.Define("b", Query.From("machines").Plan), "line", Map());
            _syncs.Add(byLine);
            Assert.IsFalse(byLine.FollowsChangeSets, "a non-unique key");
            Assert.IsFalse(Sync(Query.From("machines").Extend(new NamedExpr("at", new CallExpr("now", new ScalarExpr[0]))).Plan, name: "c").FollowsChangeSets,
                "a non-deterministic function (per the function registry)");
            Assert.IsFalse(Sync(Query.From("machines").Where(new BinaryExpr(BinaryOperator.Greater, new ColumnExpr("machines.temperature"), new LiteralExpr(0.0))).Plan, name: "d").FollowsChangeSets,
                "a qualified column");
            Assert.IsTrue(Sync(Query.From("machines").Extend(new NamedExpr("hot", new CallExpr("abs", new ScalarExpr[] { new ColumnExpr("temperature") }))).Plan, name: "e").FollowsChangeSets,
                "a deterministic function is fine");
            _ctx.Datasets.CreateGraph("g");
            Assert.IsFalse(Sync(new ScanNode("g"), name: "f").FollowsChangeSets, "a graph");
            Assert.IsFalse(Sync(new ScanNode("g", "nodes"), name: "h").FollowsChangeSets, "a graph collection");

            // a non-unique key in full mode: one entity per key, the last row wins
            byLine.Update();
            Assert.AreEqual(4, byLine.Count);
        }

        // 8, 9 — predicate selections filter the view's rows, are re-evaluated on value changes, and are not converted
        [Test]
        public void PredicateSelection_FiltersViewRows_DoesNotRerunView_AndIsNotConverted()
        {
            var (s, sel, selection) = WithSelection();
            selection.SetPredicate(new BinaryExpr(BinaryOperator.GreaterOrEqual, new ColumnExpr("temperature"), new LiteralExpr(29.0)));
            var fresh = _ctx.Views["v"].Result;
            long scanned = _ctx.Diagnostics.RowsScanned;
            sel.Update();
            Assert.AreEqual(scanned, _ctx.Diagnostics.RowsScanned, "the view's rows are filtered; its plan is not run again");
            CollectionAssert.AreEqual(new long[] { 9, 10 }, Tagged(s));

            _machines.Patch(2L, new Dictionary<string, object> { ["temperature"] = 50.0 });
            s.Update();
            sel.Update();
            CollectionAssert.AreEqual(new long[] { 2, 9, 10 }, Tagged(s), "a value change moves a row into the predicate");

            int evaluations = sel.Evaluations;
            s.TryGetEntity(5L, out var e5);
            Em.AddComponent<DataSelected>(e5);
            sel.Update();
            Assert.AreEqual(SelectionKind.Predicate, selection.Kind, "not turned into a point selection");
            Assert.AreEqual(0, sel.SelectionWrites);
            CollectionAssert.AreEqual(new long[] { 2, 9, 10 }, Tagged(s), "the tag is put back to match the predicate");
            Assert.AreEqual(evaluations + 1, sel.Evaluations);
            sel.Update();
            Assert.AreEqual(evaluations + 1, sel.Evaluations, "nothing changed: no evaluation");
        }

        [Test]
        public void GraphSelection_UsesNodeIds_AndStaysGraph()
        {
            var (s, sel, selection) = WithSelection();
            selection.SetGraph(new object[] { 3L, 5L }, new object[] { 7L });   // edge id 7 is not node 7
            sel.Update();
            CollectionAssert.AreEqual(new long[] { 3, 5 }, Tagged(s));

            s.TryGetEntity(6L, out var e6);
            Em.AddComponent<DataSelected>(e6);
            sel.Update();
            Assert.AreEqual(SelectionKind.Graph, selection.Kind);
            CollectionAssert.AreEquivalent(new object[] { 3L, 5L, 6L }, selection.NodeIds.ToList());
            CollectionAssert.AreEquivalent(new object[] { 7L }, selection.EdgeIds.ToList());
            CollectionAssert.AreEqual(new long[] { 3, 5, 6 }, Tagged(s));
        }

        // 11 — the system: per world, one failing sync does not stop the others, disposed syncs refused and dropped
        private sealed class ThrowingSync : IEntitySync
        {
            public ThrowingSync(World w) { World = w; }
            public World World { get; }
            public bool IsDisposed { get; private set; }
            public int Calls;
            public void Update() { Calls++; throw new System.InvalidOperationException("sync failed"); }
            public void Dispose() => IsDisposed = true;
        }

        [Test]
        public void SyncSystem_PerWorld_SkipsFailing_RefusesDisposed()
        {
            Fill(5);
            var s = Sync(Query.From("machines").Plan);
            var bad = new ThrowingSync(_world);
            DataCoreEntitySyncSystem.Register(bad);
            DataCoreEntitySyncSystem.Register(s);
            Assert.AreEqual(2, DataCoreEntitySyncSystem.RegisteredCount(_world));

            var system = _world.GetOrCreateSystemManaged<DataCoreEntitySyncSystem>();
            UnityEngine.TestTools.LogAssert.Expect(UnityEngine.LogType.Exception, new System.Text.RegularExpressions.Regex("sync failed"));
            system.Update();
            Assert.AreEqual(1, bad.Calls);
            Assert.AreEqual(5, s.Count, "a throwing sync does not stop the others");

            var other = new World("other");
            try
            {
                other.GetOrCreateSystemManaged<DataCoreEntitySyncSystem>().Update();
                Assert.AreEqual(1, bad.Calls, "only the system of the sync's world updates it");
            }
            finally { other.Dispose(); }

            bad.Dispose();
            Assert.Throws<System.ObjectDisposedException>(() => DataCoreEntitySyncSystem.Register(bad));
            system.Update();
            Assert.AreEqual(1, DataCoreEntitySyncSystem.RegisteredCount(_world), "disposed syncs are dropped");

            var w2 = new World("teardown");
            var s2 = new DataViewEntitySync<MachineState>(w2, _ctx, _ctx.Views["v"], "id", Map());
            w2.GetOrCreateSystemManaged<DataCoreEntitySyncSystem>();
            DataCoreEntitySyncSystem.Register(s2);
            Assert.AreEqual(1, DataCoreEntitySyncSystem.RegisteredCount(w2));
            w2.Dispose();
            Assert.AreEqual(0, DataCoreEntitySyncSystem.RegisteredCount(w2), "registrations end with the world");
            s2.Dispose();
            s.Dispose();
            Assert.AreEqual(0, DataCoreEntitySyncSystem.RegisteredCount(_world), "disposing unregisters");
        }

        // nits — zero-size components refused; extra components deduped whatever their access mode
        [Test]
        public void ZeroSizedComponent_IsRefused_ExtraComponentsDedupedIgnoringAccess()
        {
            Fill(2);
            var view = _ctx.Views.Define("v", Query.From("machines").Plan);
            Assert.Throws<System.ArgumentException>(() => new DataViewEntitySync<DataSelected>(_world, _ctx, view, "id", new EntityFieldMap<DataSelected>()));
            var s = new DataViewEntitySync<MachineState>(_world, _ctx, view, "id", Map(), new EntitySyncOptions
            {
                ExtraComponents = new[] { ComponentType.ReadOnly<MachineState>(), ComponentType.ReadOnly<DataSelected>(), ComponentType.ReadWrite<DataSelected>() }
            });
            _syncs.Add(s);
            s.Update();
            Assert.IsTrue(s.TryGetEntity(1L, out var e) && Em.HasComponent<DataSelected>(e));
            Assert.AreEqual(2, s.Count);
        }
    }
}
