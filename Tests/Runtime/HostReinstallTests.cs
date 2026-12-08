using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using AroAro.DataCore.Connectivity;
using AroAro.DataCore.Model;
using AroAro.DataCore.Platform;
using AroAro.DataCore.UnityIntegration;
using AroAro.DataCore.Workspaces;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace AroAro.DataCore.Tests
{
    /// <summary>
    /// <c>UnityHostBootstrap.InstallHost()</c> keeps the mounts of the platform it replaces, and the editor's Play mode
    /// hook keeps a credential store the app set itself (P10 follow-up "InstallHost keeps mounts").
    /// </summary>
    public sealed class HostReinstallTests
    {
        private string _root, _content;

        [SetUp]
        public void SetUp()
        {
            _root = Path.Combine(Application.temporaryCachePath, "dc-reinstall-" + Guid.NewGuid().ToString("N"));
            _content = Path.Combine(_root, "DataCore");
            Directory.CreateDirectory(Path.Combine(_content, "tables"));
            File.WriteAllText(Path.Combine(_content, "tables", "notes.csv"), "id,note\n1,first\n2,second\n");
            File.WriteAllText(Path.Combine(_content, ContentManifest.DefaultFileName),
                ContentManifest.Build(new ManagedFileSystem(_content), "", "v1").ToJson().ToJson(true));
        }

        [TearDown]
        public void TearDown()
        {
            ShippedContent.Unmount();
            try { Directory.Delete(_root, true); } catch (IOException) { }
        }

        private static IEnumerator Await(Task task, float seconds = 30)
        {
            float until = Time.realtimeSinceStartup + seconds;
            while (!task.IsCompleted && Time.realtimeSinceStartup < until) yield return null;
            Assert.IsTrue(task.IsCompleted, "timed out");
        }

        private static int ReadNotes(DataContext ctx)
        {
            var options = SourceOptions.Import();
            options.Connection["root"] = "shipped:/tables";
            options.Dataset = "notes.csv";
            ctx.Sources.Register("notes", new FileConnector(), options);
            return ctx.Datasets.GetTable("notes").Count;
        }

        [UnityTest]
        public IEnumerator InstallHost_After_Mounting_Keeps_Shipped_For_Old_And_New_Contexts()
        {
            var t = ShippedContent.MountAsync(new ShippedContentOptions { Source = _content });
            yield return Await(t);
            Assert.IsNull(t.Exception, t.Exception?.ToString());
            Assert.IsTrue(ShippedContent.IsMounted);
            var before = DataPlatform.Current;

            using (var early = DataContext.Create())
            {
                UnityHostBootstrap.InstallHost();
                Assert.AreNotSame(before, DataPlatform.Current, "InstallHost installs a new platform");
                Assert.IsTrue(ShippedContent.IsMounted, "the shipped: mount survives InstallHost");
                var now = (MountedFileSystem)DataPlatform.Current.FileSystem;
                Assert.IsTrue(now.SharesMountsWith((MountedFileSystem)before.FileSystem));
                Assert.IsInstanceOf<ManagedFileSystem>(now.Default);

                using (var late = DataContext.Create())
                {
                    Assert.AreSame(DataPlatform.Current, late.Platform);
                    Assert.AreSame(before, early.Platform);
                    Assert.AreEqual(2, ReadNotes(late), "a context created after InstallHost reads shipped:");
                    Assert.AreEqual(2, ReadNotes(early), "a context created before InstallHost reads shipped:");

                    // Unmounting (and mounting again) is seen through both platforms.
                    Assert.IsTrue(ShippedContent.Unmount());
                    Assert.IsFalse(ShippedContent.IsMounted);
                    Assert.Throws<CapabilityNotSupportedException>(() => early.Platform.FileSystem.OpenRead("shipped:/tables/notes.csv"));
                    t = ShippedContent.MountAsync(new ShippedContentOptions { Source = _content });
                    yield return Await(t);
                    Assert.IsNull(t.Exception, t.Exception?.ToString());
                    Assert.IsTrue(ShippedContent.IsMounted);
                    Assert.IsTrue(early.Platform.FileSystem.Exists("shipped:/tables/notes.csv"), "a mount made after InstallHost reaches older contexts");
                }
            }
        }

        [Test]
        public void InstallHost_Keeps_App_Mounts()
        {
            var fs = (MountedFileSystem)DataPlatform.Current.FileSystem;
            var mem = new InMemoryFileSystem();
            using (var w = new StreamWriter(mem.OpenWrite("a.txt"))) w.Write("app");
            fs.Mount("dc-reinstall-app", mem, readOnly: true);
            try
            {
                UnityHostBootstrap.InstallHost();
                Assert.IsTrue(DataPlatform.Current.FileSystem.Exists("dc-reinstall-app:/a.txt"));
                CollectionAssert.Contains(((MountedFileSystem)DataPlatform.Current.FileSystem).Mounts, "dc-reinstall-app");
            }
            finally { ((MountedFileSystem)DataPlatform.Current.FileSystem).Unmount("dc-reinstall-app"); }
            Assert.IsFalse(fs.TryGetMount("dc-reinstall-app", out _));
        }

#if UNITY_EDITOR
        /// <summary>
        /// The order Unity raises Play mode events in, recorded by <see cref="PlayModeOrderProbe"/>; an app store set in
        /// <c>BeforeSceneLoad</c> and a mount made in a component's Awake must both survive <c>EnteredPlayMode</c>,
        /// whose editor hook (<c>EditorCredentialStore.Install</c>) used to replace the store and the platform.
        /// </summary>
        [UnityTest]
        public IEnumerator An_App_Store_Set_In_BeforeSceneLoad_And_An_Awake_Mount_Survive_EnteredPlayMode()
        {
            float until = Time.realtimeSinceStartup + 10;
            while (!PlayModeOrderProbe.EnteredPlayMode && Time.realtimeSinceStartup < until) yield return null;
            for (int i = 0; i < 3; i++) yield return null;
            Debug.Log("DataCore Play mode order: " + string.Join(" < ", PlayModeOrderProbe.Events));
            Assert.IsTrue(PlayModeOrderProbe.EnteredPlayMode, "EnteredPlayMode was not raised");
            Assert.IsNotNull(PlayModeOrderProbe.AppStore, "the BeforeSceneLoad hook did not run");
            int before = PlayModeOrderProbe.Events.FindIndex(e => e.StartsWith("BeforeSceneLoad"));
            int entered = PlayModeOrderProbe.Events.FindIndex(e => e.StartsWith("EnteredPlayMode"));
            Assert.Less(before, entered, "BeforeSceneLoad runs before EnteredPlayMode (the case this guards)");
            Assert.AreSame(PlayModeOrderProbe.AppStore, UnityHostBootstrap.Credentials, "the app's store was replaced");
            Assert.AreSame(PlayModeOrderProbe.AppStore, DataPlatform.Current.Credentials);
            Assert.IsTrue(DataPlatform.Current.FileSystem.Exists("dc-probe-awake:/awake.txt"), "the mount made in Awake was dropped");
            Assert.IsTrue(DataPlatform.Current.FileSystem.Exists("dc-probe-scene:/scene.txt"), "the mount made after the scene loaded was dropped");
        }
#endif
    }

#if UNITY_EDITOR
    /// <summary>Records when Unity raises Play mode events, and acts as an app would at each of them.</summary>
    internal static class PlayModeOrderProbe
    {
        public static readonly List<string> Events = new List<string>();
        public static bool EnteredPlayMode;
        public static ICredentialStore AppStore;

        private static void Log(string e) => Events.Add($"{e} (frame {Time.frameCount})");

        [UnityEditor.InitializeOnLoadMethod]
        private static void Watch()
            => UnityEditor.EditorApplication.playModeStateChanged += s =>
            {
                if (s != UnityEditor.PlayModeStateChange.EnteredPlayMode) return;
                Log("EnteredPlayMode");
                EnteredPlayMode = true;
            };

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void Reset() { Events.Clear(); EnteredPlayMode = false; AppStore = null; Log("SubsystemRegistration"); }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        private static void BeforeSceneLoad()
        {
            Log("BeforeSceneLoad");
            AppStore = new ForwardingStore(UnityHostBootstrap.Credentials);   // the app's own store (here: over the editor's)
            UnityHostBootstrap.Credentials = AppStore;
            UnityHostBootstrap.InstallHost();
            UnityEngine.SceneManagement.SceneManager.sceneLoaded += (scene, _) => Log($"sceneLoaded '{scene.name}'");
            var go = new GameObject("dc-play-order-probe");
            UnityEngine.Object.DontDestroyOnLoad(go);
            go.AddComponent<PlayModeOrderProbeBehaviour>();
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void AfterSceneLoad()
        {
            Log("AfterSceneLoad (scene Awake/OnEnable done)");
            Mount("dc-probe-scene", "scene.txt");
        }

        internal static void Mount(string name, string file)
        {
            var mem = new InMemoryFileSystem();
            using (var w = new StreamWriter(mem.OpenWrite(file))) w.Write(name);
            ((MountedFileSystem)DataPlatform.Current.FileSystem).Mount(name, mem, readOnly: true);
        }

        private sealed class ForwardingStore : ICredentialStore
        {
            private readonly ICredentialStore _inner;
            public ForwardingStore(ICredentialStore inner) { _inner = inner; }
            public bool TryGet(string key, out string secret) => _inner.TryGet(key, out secret);
            public void Set(string key, string secret) => _inner.Set(key, secret);
            public bool Remove(string key) => _inner.Remove(key);
        }
    }

    internal sealed class PlayModeOrderProbeBehaviour : MonoBehaviour
    {
        private bool _updated;

        private void Awake()
        {
            PlayModeOrderProbe.Events.Add($"Awake of a component added in BeforeSceneLoad (frame {Time.frameCount})");
            PlayModeOrderProbe.Mount("dc-probe-awake", "awake.txt");
        }

        private void Start() => PlayModeOrderProbe.Events.Add($"Start (frame {Time.frameCount})");

        private void Update()
        {
            if (_updated) return;
            _updated = true;
            PlayModeOrderProbe.Events.Add($"first Update (frame {Time.frameCount})");
        }
    }
#endif
}
