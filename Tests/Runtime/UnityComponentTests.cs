using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using AroAro.DataCore.Agent;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Reactive;
using AroAro.DataCore.Serialization;
using AroAro.DataCore.UnityIntegration;
using NUnit.Framework;
using Unity.Collections;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace AroAro.DataCore.Tests
{
    using Query = AroAro.DataCore.Plan.Query;

    /// <summary>
    /// CHECKLIST P4 (Unity): 14.1-01, 14.1-03, 14.2-01…03, 14.3-01, 03…07, 10…13, 15.2-01 (scene
    /// reacts), 18-14, 20-11, 24-06. PlayMode: real component lifecycle and the per-frame pump.
    /// </summary>
    public sealed class UnityComponentTests
    {
        private readonly List<Object> _created = new List<Object>();
        private DataContextBehaviour _host;
        private DataContext Ctx => _host.Context;

        private static Dictionary<string, object> R(params (string, object)[] f) => f.ToDictionary(x => x.Item1, x => x.Item2);

        private T Make<T>(string name, GameObject parent = null) where T : Component
        {
            var go = new GameObject(name);
            if (parent) go.transform.SetParent(parent.transform);
            _created.Add(go);
            return go.AddComponent<T>();
        }

        private static IEnumerator Until(Func<bool> condition, float seconds = 5f)
        {
            float end = Time.realtimeSinceStartup + seconds;
            while (!condition() && Time.realtimeSinceStartup < end) yield return null;
            Assert.IsTrue(condition(), "condition not reached in time");
        }

        [SetUp]
        public void SetUp()
        {
            var go = new GameObject("context");
            go.SetActive(false);
            _created.Add(go);
            _host = go.AddComponent<DataContextBehaviour>();
            _host.Scope = DataContextScope.Component;
            go.SetActive(true);
            var machines = Ctx.Datasets.CreateTable("machines", Schema.Builder()
                .Add(new Field("machine_id", DataType.String, false).WithRole(FieldRoles.EntityId).WithSemanticType("machine"))
                .Add("temperature", DataType.Float64).PrimaryKey("machine_id").Build());
            machines.Insert(R(("machine_id", "M1"), ("temperature", 50.0)));
            machines.Insert(R(("machine_id", "M2"), ("temperature", 80.0)));
            Ctx.Identity.Map("machine", "machines", "machine_id");
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var o in _created) if (o) Object.DestroyImmediate(o);
            _created.Clear();
        }

        [Test]
        public void Context_Scopes_Resolve_And_Release()
        {
            var child = Make<DataViewComponent>("child", _host.gameObject);
            Assert.AreSame(Ctx, child.Context);                       // nearest up the hierarchy

            var app = DataContextBehaviour.CreateApplicationContext("app-ctx");
            _created.Add(app.gameObject);
            var loose = Make<DataSelectionBinding>("loose");
            Assert.AreSame(app.Context, loose.Context);                // falls back to the application context
            Assert.AreSame(app.Context, DataCoreEditorComponent.SharedContext);

            var manual = DataContext.Create();
            loose.UseContext(manual);                                 // manual lifetime
            Assert.AreSame(manual, loose.Context);

            var ctx = Ctx;
            Object.DestroyImmediate(_host.gameObject);
            Assert.IsTrue(ctx.IsDisposed);                            // released with its owner
            Assert.IsFalse(manual.IsDisposed);                        // not owned: not disposed
            manual.Dispose();
        }

        [UnityTest]
        public IEnumerator View_Component_Raises_Events_On_The_Main_Thread()
        {
            var view = Make<DataViewComponent>("view", _host.gameObject);
            int rows = -1;
            int thread = -1;
            view.onRowCount.AddListener(n => { rows = n; thread = System.Threading.Thread.CurrentThread.ManagedThreadId; });
            view.SetQuery(Query.From("machines").Where("temperature", CompareOp.Greater, 60.0));
            yield return Until(() => rows == 1);
            Assert.AreEqual(System.Threading.Thread.CurrentThread.ManagedThreadId, thread);
            Ctx.Datasets.GetTable("machines").Insert(R(("machine_id", "M3"), ("temperature", 99.0)));
            yield return Until(() => rows == 2);
        }

        [UnityTest]
        public IEnumerator Property_Bindings_Map_Fields_To_Transform_And_Material()
        {
            var m1 = Make<DataEntityBinding>("M1", _host.gameObject);
            m1.Bind("machine", "M1");
            var scale = m1.gameObject.AddComponent<DataPropertyBinding>();
            scale.Configure("machines", "temperature", "transform.localScale.y",
                new ValueMapping { Kind = MappingKind.Linear, InputMin = 0, InputMax = 100, OutputMin = 0, OutputMax = 10 });
            yield return Until(() => Mathf.Approximately(m1.transform.localScale.y, 5f));

            var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
            _created.Add(cube);
            cube.transform.SetParent(_host.transform);
            cube.AddComponent<DataEntityBinding>().Bind("machine", "M2");
            var color = cube.AddComponent<DataPropertyBinding>();
            color.Configure("machines", "temperature", "renderer.material.color",
                new ValueMapping { Kind = MappingKind.Gradient, InputMin = 0, InputMax = 100 });
            yield return Until(() => color.LastApplied is float[]);
            var block = new MaterialPropertyBlock();
            cube.GetComponent<Renderer>().GetPropertyBlock(block);
            var c = block.HasColor("_BaseColor") ? block.GetColor("_BaseColor") : block.GetColor("_Color");
            Assert.AreEqual(0.8f, c.r, 1e-4);                         // 80 on a blue→red gradient over [0, 100]
            Assert.AreEqual(0.2f, c.b, 1e-4);

            // Data changes flow to the scene; all bindings over 'machines' share one view.
            Ctx.Datasets.GetTable("machines").Patch("M1", R(("temperature", 20.0)));
            yield return Until(() => Mathf.Approximately(m1.transform.localScale.y, 2f));
            Assert.AreEqual(1, Ctx.Views.All.Count(v => v.Name == "binding:machines"));
            Assert.IsNotNull(BindingAdapters.Resolve(Ctx, cube, "renderer.material:_Metallic"));
            Assert.IsNull(BindingAdapters.Resolve(Ctx, cube, "rigidbody.mass"));
        }

        [UnityTest]
        public IEnumerator Stream_And_Source_Components_Feed_Live_Data_Into_Views()
        {
            var streamGo = Make<DataStreamComponent>("telemetry", _host.gameObject);
            streamGo.Create(Schema.Builder().Add("machine_id", DataType.String).Add("temp", DataType.Float64).Build(),
                new AroAro.DataCore.Streaming.StreamOptions { KeyField = "machine_id", PublishInterval = TimeSpan.FromMilliseconds(50) });
            long published = -1;
            streamGo.onPublished.AddListener(v => published = v);
            for (int i = 0; i < 100; i++) Assert.IsTrue(streamGo.Publish(("machine_id", "M" + (i % 2)), ("temp", 60.0 + i)));
            yield return Until(() => published >= 0 && Ctx.Datasets.GetTable("telemetry").Count == 2);
            Assert.AreEqual(159.0, Ctx.Datasets.GetTable("telemetry").Find("M1")["temp"]);   // latest state per machine

            var src = Make<DataSourceComponent>("plant", _host.gameObject);
            src.gameObject.SetActive(false);
            src.Configure("messages", AroAro.DataCore.Connectivity.SourceMode.LiveSubscription, "unity/plant/#", new Dictionary<string, string>
            {
                ["endpoint"] = "memory://unity",
                ["schema"] = Schema.Builder().Add("machine_id", DataType.String).Add("load", DataType.Float64).Build().ToJson().ToJson()
            });
            string status = null;
            src.onStatus.AddListener(s => status = s);
            src.gameObject.SetActive(true);
            yield return Until(() => status == "Connected");
            AroAro.DataCore.Connectivity.InMemoryBroker.Shared.Publish("unity/plant/m1", "{\"machine_id\":\"M1\",\"load\":0.7}");
            yield return Until(() => Ctx.Datasets.TryGet("plant", out var t) && ((DataTable)t).Count == 1);
        }

        [UnityTest]
        public IEnumerator Workspace_Component_Scopes_Everything_Below_It()
        {
            var wsGo = new GameObject("what-if");
            _created.Add(wsGo);
            wsGo.transform.SetParent(_host.transform);
            var ws = wsGo.AddComponent<DataWorkspaceComponent>();
            var view = Make<DataViewComponent>("hot-in-ws", wsGo);
            int rows = -1;
            view.onRowCount.AddListener(n => rows = n);
            view.SetQuery(Query.From("machines").Where("temperature", CompareOp.Greater, 60.0));
            yield return Until(() => rows == 1);
            Assert.AreSame(ws.WorkspaceContext, view.Context);
            Assert.AreNotSame(Ctx, view.Context);

            ws.WorkspaceContext.Datasets.GetTable("machines").Patch("M1", R(("temperature", 75.0)));
            yield return Until(() => rows == 2);                          // the workspace changed …
            Assert.AreEqual(50.0, Ctx.Datasets.GetTable("machines").Find("M1")["temperature"]); // … the main data did not
            Assert.AreEqual("machines: +0 ~1 -0", ws.CompareToBase().Summary);
            Assert.IsTrue(ws.MergeIntoBase().Applied);
            Assert.AreEqual(75.0, Ctx.Datasets.GetTable("machines").Find("M1")["temperature"]);
            Assert.IsTrue(Ctx.Workspaces.TryGet("what-if", out _));
        }

        [UnityTest]
        public IEnumerator Visibility_Binding_Can_Switch_Its_Own_Object_Back_On()
        {
            var m1 = Make<DataEntityBinding>("M1-visible", _host.gameObject);
            m1.Bind("machine", "M1");
            var vis = m1.gameObject.AddComponent<DataPropertyBinding>();
            vis.Configure("machines", "temperature", "gameObject.active",
                new ValueMapping { Kind = MappingKind.Linear, InputMin = 60, InputMax = 61, OutputMin = 0, OutputMax = 1 });
            yield return Until(() => !m1.gameObject.activeSelf);       // 50 → 0 → hidden
            Ctx.Datasets.GetTable("machines").Patch("M1", R(("temperature", 70.0)));
            yield return Until(() => m1.gameObject.activeSelf);        // still listening while inactive
        }

        [UnityTest]
        public IEnumerator Entities_Follow_And_Drive_The_Shared_Selection()
        {
            var a = Make<DataEntityBinding>("A", _host.gameObject);
            a.Bind("machine", "M1", "picked");
            var b = Make<DataEntityBinding>("B", _host.gameObject);
            b.Bind("machine", "M2", "picked");
            bool aSelected = false;
            a.onSelectedChanged.AddListener(v => aSelected = v);

            // scene → data (reverse mapping, e.g. from a raycast hit on a child collider)
            var child = new GameObject("collider");
            child.transform.SetParent(b.transform);
            DataEntityBinding.Of(child).Select();
            Assert.AreEqual(new object[] { "M2" }, Ctx.Selections["picked"].Ids.ToArray());
            Assert.AreSame(a, DataEntityBinding.Find("machine", "M1").Single());

            // data → scene: an agent changes the shared selection, the object reacts (SPEC §15.2 last step)
            new AgentToolbox(Ctx).Invoke("set_selection", JsonNode.Parse("{\"name\":\"picked\",\"ids\":[\"M1\"]}"));
            yield return Until(() => aSelected);
            yield return Until(() => !b.IsSelected);
        }

        [UnityTest]
        public IEnumerator Parameter_And_Selection_Bindings_Connect_To_UI_Events()
        {
            Ctx.Parameters.Create("threshold", 10.0);
            var p = Make<DataParameterBinding>("param", _host.gameObject);
            float shown = -1;
            p.onValueNumber.AddListener(v => shown = v);
            p.Bind("threshold");
            yield return Until(() => Mathf.Approximately(shown, 10f));
            p.SetFloat(42.5f);                                        // e.g. Slider.onValueChanged
            Assert.AreEqual(42.5, Ctx.Parameters["threshold"].Value);
            Assert.AreEqual("ui:param", Ctx.Parameters["threshold"].History.Last().Source);
            Ctx.Parameters["threshold"].Set(7.0);
            yield return Until(() => Mathf.Approximately(shown, 7f));

            var s = Make<DataSelectionBinding>("sel", _host.gameObject);
            int count = -1;
            s.onCount.AddListener(n => count = n);
            s.Bind("brush");
            s.ToggleId("M1");
            s.AddId("M2");
            yield return Until(() => count == 2);
            s.Clear();
            yield return Until(() => count == 0);
        }

        [UnityTest]
        public IEnumerator Operator_Component_Runs_And_Saves_Its_Output()
        {
            var g = Ctx.Datasets.CreateGraph("links");
            foreach (var n in new[] { "M1", "M2", "M3" }) g.AddNode(n);
            g.AddEdge("M1", "M2"); g.AddEdge("M2", "M3"); g.AddEdge("M3", "M1");
            var op = Make<DataOperatorComponent>("pagerank", _host.gameObject);
            op.Configure("pagerank", new Dictionary<string, string> { ["graph"] = "links" }, "{\"damping\": 0.9}", "scores", "machine_rank");
            bool done = false;
            string failed = null;
            op.onCompleted.AddListener(() => done = true);
            op.onFailed.AddListener(e => failed = e);
            Assert.IsNotNull(op.Run());
            yield return Until(() => done || failed != null);
            Assert.IsNull(failed);
            Assert.AreEqual(1f, op.Progress, 1e-6);
            Assert.AreEqual(3, Ctx.Datasets.GetTable("machine_rank").Count);

            op.Configure("pagerank", new Dictionary<string, string> { ["graph"] = "links" }, "{\"nope\": 1}");
            Assert.IsNull(op.Run());
            Assert.That(failed, Does.Contain("nope"));
        }

        [Test]
        public void Batch_Export_To_NativeArray_Matrices_And_ComputeBuffer()
        {
            var r = Ctx.Queries.Execute(Query.From("machines").Extend(new NamedExpr("y", Query.Col("temperature") / 10.0))
                .Extend(new NamedExpr("zero", Query.Lit(0.0))).OrderBy("machine_id").Plan);
            using (var a = DataBatchExport.ToNativeArray(r, "temperature", Allocator.Temp))
                CollectionAssert.AreEqual(new[] { 50f, 80f }, a.ToArray());
            using (var m = DataBatchExport.ToMatrices(r, "zero", "y", "zero", allocator: Allocator.Temp))
                Assert.AreEqual(8f, m[1].GetColumn(3).y, 1e-5);
            if (SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null) return; // -nographics
            using var buffer = new ComputeBufferScope(DataBatchExport.ToComputeBuffer(r, "temperature", "y"));
            var data = new float[4];
            buffer.Buffer.GetData(data);
            CollectionAssert.AreEqual(new[] { 50f, 5f, 80f, 8f }, data);
        }

        private sealed class ComputeBufferScope : IDisposable
        {
            public ComputeBufferScope(ComputeBuffer b) { Buffer = b; }
            public ComputeBuffer Buffer { get; }
            public void Dispose() => Buffer.Release();
        }

#if UNITY_2023_2_OR_NEWER && DATACORE_UITOOLKIT
        [UnityTest]
        public IEnumerator UI_Toolkit_Source_Versions_Follow_The_View()
        {
            var view = Ctx.Views.Define("hot", Query.From("machines").Where("temperature", CompareOp.Greater, 60.0).Plan);
            using var source = new DataViewSource(view);
            yield return Until(() => source.Count == 1);
            long before = source.GetViewHashCode();
            var changed = new List<string>();
            source.propertyChanged += (_, e) => changed.Add(e.propertyName.ToString());
            Ctx.Datasets.GetTable("machines").Insert(R(("machine_id", "M9"), ("temperature", 70.0)));
            yield return Until(() => source.Count == 2);
            Assert.Greater(source.GetViewHashCode(), before);
            Assert.Contains("Rows", changed);

            Ctx.Parameters.Create("label", "a");
            using var p = new DataParameterSource(Ctx.Parameters["label"]);
            p.Value = "b";                                            // two-way
            Assert.AreEqual("b", Ctx.Parameters["label"].Value);
        }
#endif
    }
}
