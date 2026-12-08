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
    }
}
