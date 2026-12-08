using System.IO;
using AroAro.DataCore.Editor;
using AroAro.DataCore.Model;
using AroAro.DataCore.Platform;
using AroAro.DataCore.UnityIntegration;
using AroAro.DataCore.Workspaces;
using NUnit.Framework;

namespace AroAro.DataCore.Tests
{
    /// <summary>
    /// The editor's Play mode hook (<c>EditorCredentialStore.Install</c>) never replaces a store the app set itself,
    /// and its <c>InstallHost</c> keeps the mounts (P10 follow-up "InstallHost keeps mounts").
    /// </summary>
    public sealed class CredentialHookTests
    {
        private const string MountName = "dc-hook-review";

        [TearDown]
        public void TearDown()
        {
            ShippedContent.Unmount();
            ((MountedFileSystem)DataPlatform.Current.FileSystem).Unmount(MountName);
            UnityHostBootstrap.SetEditorCredentials(new EditorCredentialStore());
            UnityHostBootstrap.InstallHost();
        }

        private static void MountProbe()
        {
            var mem = new InMemoryFileSystem();
            using (var w = new StreamWriter(mem.OpenWrite("x.txt"))) w.Write("x");
            ((MountedFileSystem)DataPlatform.Current.FileSystem).Mount(MountName, mem, readOnly: true);
        }

        [Test]
        public void Entering_Play_Mode_Keeps_An_App_Store_And_The_Mounts()
        {
            var app = new InMemoryCredentialStore();
            UnityHostBootstrap.Credentials = app;                                  // as an app does in BeforeSceneLoad
            UnityHostBootstrap.InstallHost();
            MountProbe();                                                          // as a component's Awake does

            EditorCredentialStore.Install(playing: true);                          // what EnteredPlayMode runs
            Assert.AreSame(app, UnityHostBootstrap.Credentials);
            Assert.AreSame(app, DataPlatform.Current.Credentials);
            Assert.IsTrue(DataPlatform.Current.FileSystem.Exists(MountName + ":/x.txt"));

            EditorCredentialStore.Install(playing: false);                         // set outside Play mode: kept in edit mode too
            Assert.AreSame(app, UnityHostBootstrap.Credentials);
        }

        [Test]
        public void The_Editor_Stores_Are_Swapped_Without_Losing_Mounts()
        {
            UnityHostBootstrap.SetEditorCredentials(new EditorCredentialStore());
            UnityHostBootstrap.InstallHost();
            MountProbe();

            EditorCredentialStore.Install(playing: true);
            var play = UnityHostBootstrap.Credentials as PlayModeCredentialStore;
            Assert.IsNotNull(play, "the editor's own store is wrapped in Play mode");
            Assert.IsFalse(UnityHostBootstrap.AppCredentials);
            Assert.IsTrue(DataPlatform.Current.FileSystem.Exists(MountName + ":/x.txt"), "Install(playing: true) dropped a mount");

            EditorCredentialStore.Install(playing: false);
            Assert.AreSame(play.Persistent, UnityHostBootstrap.Credentials);
            Assert.IsTrue(DataPlatform.Current.FileSystem.Exists(MountName + ":/x.txt"), "Install(playing: false) dropped a mount");
        }

        [Test]
        public void A_Store_Set_While_Playing_Is_Kept_Until_Edit_Mode()
        {
            var app = new InMemoryCredentialStore();
            UnityHostBootstrap.Credentials = app;
            UnityHostBootstrap.AppCredentialsSetWhilePlaying = true;               // as if set in BeforeSceneLoad
            UnityHostBootstrap.InstallHost();

            EditorCredentialStore.Install(playing: true);
            Assert.AreSame(app, UnityHostBootstrap.Credentials);

            EditorCredentialStore.Install(playing: false);                         // Play mode ended: the editor's store again
            Assert.IsInstanceOf<EditorCredentialStore>(UnityHostBootstrap.Credentials);
            Assert.IsInstanceOf<EditorCredentialStore>(DataPlatform.Current.Credentials);
            Assert.IsFalse(UnityHostBootstrap.AppCredentials);
            Assert.IsFalse(UnityHostBootstrap.AppCredentialsSetWhilePlaying);
        }

        [Test]
        public void An_Editor_Store_Set_In_Edit_Mode_Is_Wrapped_In_Play_Mode()
        {
            const string key = "dc-hook-review-wrap";
            var editor = new EditorCredentialStore();
            UnityHostBootstrap.Credentials = editor;                               // the app's own, but EditorPrefs-backed
            UnityHostBootstrap.InstallHost();
            try
            {
                EditorCredentialStore.Install(playing: true);
                var play = UnityHostBootstrap.Credentials as PlayModeCredentialStore;
                Assert.IsNotNull(play, "runtime writes would reach EditorPrefs");
                Assert.AreSame(editor, play.Persistent);
                play.Set(key, "runtime");
                Assert.IsFalse(editor.TryGet(key, out _));
            }
            finally { editor.Remove(key); }
        }

        private string MountShipped()
        {
            var dir = Path.Combine(UnityEngine.Application.temporaryCachePath, "dc-hook-" + System.Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "notes.csv"), "id\n1\n");
            var t = ShippedContent.MountAsync(new ShippedContentOptions { Source = dir, Materialize = Materialize.Direct });
            Assert.IsTrue(t.IsCompleted && !t.IsFaulted, t.Exception?.ToString());  // Direct mounts without awaiting
            Assert.IsTrue(ShippedContent.IsMounted);
            return dir;
        }

        private static void AssertFreshSession(IDataPlatform before)
        {
            Assert.IsNull(ShippedContent.Current);
            Assert.IsFalse(ShippedContent.IsMounted);
            var now = (MountedFileSystem)DataPlatform.Current.FileSystem;
            Assert.AreNotSame(before, DataPlatform.Current);
            Assert.IsFalse(now.SharesMountsWith((MountedFileSystem)before.FileSystem));
            CollectionAssert.AreEqual(new[] { DataLocation.Persistent }, now.Mounts);
            Assert.Throws<CapabilityNotSupportedException>(() => now.OpenRead("shipped:/notes.csv"));
            Assert.IsFalse(now.Exists(MountName + ":/x.txt"));
        }

        [Test]
        public void A_New_Session_Starts_With_No_Mounts()                          // what SubsystemRegistration runs
        {
            var dir = MountShipped();
            MountProbe();
            var before = DataPlatform.Current;
            try
            {
                UnityHostBootstrap.ResetSession();
                AssertFreshSession(before);
                Assert.IsTrue(before.FileSystem.Exists("shipped:/notes.csv"), "contexts of the old session keep their table");
            }
            finally { Directory.Delete(dir, true); }
        }

        [Test]
        public void Returning_To_Edit_Mode_Drops_The_Play_Mode_Mounts()
        {
            UnityHostBootstrap.SetEditorCredentials(new PlayModeCredentialStore(new EditorCredentialStore()));
            UnityHostBootstrap.InstallHost();
            var dir = MountShipped();
            MountProbe();
            var before = DataPlatform.Current;
            try
            {
                EditorCredentialStore.OnPlayModeStateChanged(UnityEditor.PlayModeStateChange.EnteredEditMode);
                AssertFreshSession(before);
                Assert.IsInstanceOf<EditorCredentialStore>(DataPlatform.Current.Credentials);
            }
            finally { Directory.Delete(dir, true); }
        }
    }
}
