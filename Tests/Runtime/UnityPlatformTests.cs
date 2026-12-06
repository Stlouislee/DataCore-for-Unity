using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using AroAro.DataCore.Model;
using AroAro.DataCore.Platform;
using AroAro.DataCore.UnityIntegration;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace AroAro.DataCore.Tests
{
    /// <summary>CHECKLIST P8 (platforms): 12.1-04, 17.2-01…03 (the Unity platform's services).</summary>
    public sealed class UnityPlatformTests
    {
        [Test]
        public void The_Unity_Platform_Installs_Network_Credentials_And_Files()
        {
            var p = UnityHostBootstrap.CreatePlatform();
            Assert.IsInstanceOf<UnityWebRequestTransport>(p.Network);
            Assert.IsNotNull(p.Credentials);
            Assert.IsTrue(p.Capabilities.Http);
            Assert.IsNotNull(p.FileSystem);                                              // desktop editor
        }

        [Test]
        public void Browser_Storage_Persists_And_Flushes_After_Each_Commit()
        {
            string name = "dc-browser-test-" + System.Guid.NewGuid().ToString("N");
            int before = BrowserStorageProvider.Flushes;
            try
            {
                using (var ctx = DataContext.Create(new DataContextOptions { Storage = new BrowserStorageProvider(name) }))
                {
                    ctx.Datasets.CreateTable("t", Schema.Builder().Key("id", DataType.Int32).Build()).Insert(new Dictionary<string, object> { ["id"] = 1 });
                }
                Assert.GreaterOrEqual(BrowserStorageProvider.Flushes - before, 2);
                using (var again = DataContext.Create(new DataContextOptions { Storage = new BrowserStorageProvider(name) }))
                    Assert.AreEqual(1, again.Datasets.GetTable("t").Count);
            }
            finally
            {
                var dir = Path.Combine(Application.persistentDataPath, name);
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
            }
        }

        [UnityTest]
        public IEnumerator Web_Requests_Report_Unreachable_Hosts_As_Network_Errors()
        {
            var t = new UnityWebRequestTransport().SendAsync(new NetworkRequest { Url = "http://127.0.0.1:9/never", Timeout = System.TimeSpan.FromSeconds(5) });
            float until = Time.realtimeSinceStartup + 10;
            while (!t.IsCompleted && Time.realtimeSinceStartup < until) yield return null;
            Assert.IsTrue(t.IsCompleted);
            Assert.IsTrue(t.IsFaulted || t.Result.StatusCode == 0 || t.Result.StatusCode >= 400);
        }
    }
}
