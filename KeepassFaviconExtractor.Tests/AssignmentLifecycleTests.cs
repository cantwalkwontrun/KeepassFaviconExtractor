using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Threading;
using System.Windows.Forms;
using KeePassLib;
using KeePassLib.Keys;
using KeePassLib.Security;
using KeePassLib.Serialization;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace FaviconExtractor
{
    [TestClass]
    public class AssignmentLifecycleTests
    {
        private PwDatabase database, active;
        private PwEntry entry;
        private FaviconExtractorExt.AssignmentTarget target;
        private byte[] png;

        [TestInitialize]
        public void SetUp()
        {
            active = database = new PwDatabase();
            database.New(new IOConnectionInfo { Path = "synthetic.kdbx" }, new CompositeKey());
            entry = new PwEntry(true, true);
            database.RootGroup.AddEntry(entry, true);
            database.Modified = false;
            target = new FaviconExtractorExt.AssignmentTarget(database, entry, () => active);
            using (var bitmap = new Bitmap(16, 16))
            using (var buffer = new MemoryStream())
            {
                bitmap.SetPixel(0, 0, Color.Green);
                bitmap.Save(buffer, ImageFormat.Png);
                png = buffer.ToArray();
            }
        }

        [TestCleanup]
        public void Close() { database.Close(); }

        [DataTestMethod]
        [DataRow("switch")]
        [DataRow("remove")]
        [DataRow("custom")]
        [DataRow("standard")]
        [DataRow("url")]
        [DataRow("android")]
        public void StaleCommitLeavesDatabaseAlone(string change)
        {
            switch (change)
            {
                case "switch": active = new PwDatabase(); break;
                case "remove": database.RootGroup.Entries.Remove(entry); break;
                case "custom": entry.CustomIconUuid = new PwUuid(true); break;
                case "standard": entry.IconId = PwIcon.EMail; break;
                case "url": entry.Strings.Set(PwDefs.UrlField, new ProtectedString(false, "https://example.test")); break;
                case "android": entry.Strings.Set("AndroidApp1", new ProtectedString(false, "example.app")); break;
            }
            PwUuid before = entry.CustomIconUuid;
            Assert.IsFalse(target.IsCurrent());
            try { target.Commit(png, CancellationToken.None); Assert.Fail("Stale assignment accepted."); }
            catch (InvalidOperationException ex) { Assert.AreEqual(FaviconExtractorExt.AssignmentTarget.Changed, ex.Message); }
            Assert.AreEqual(before, entry.CustomIconUuid);
            Assert.AreEqual(0, database.CustomIcons.Count);
            Assert.IsFalse(database.Modified);
        }

        [TestMethod]
        public void EntryTouchCanSaveWithoutLosingOrRestoringTheDirtyFlag()
        {
            bool? dirtyAtTouch = null;
            EventHandler<ObjectTouchedEventArgs> handler = (sender, args) =>
            {
                if (!ReferenceEquals(args.Object, entry)) return;
                dirtyAtTouch = database.Modified;
                database.Modified = false; // Simulate a successful save during the callback.
            };
            PwEntry.EntryTouched += handler;
            try { target.Commit(png, CancellationToken.None); }
            finally { PwEntry.EntryTouched -= handler; }
            Assert.AreEqual(true, dirtyAtTouch);
            Assert.IsFalse(database.Modified);
        }

        [TestMethod]
        public void CancellationBeforeCommitLeavesNoOrphanIcons()
        {
            Assert.ThrowsException<OperationCanceledException>(() => target.Commit(png, new CancellationToken(true)));
            Assert.AreEqual(0, database.CustomIcons.Count);
            Assert.IsTrue(entry.CustomIconUuid.IsZero);
            Assert.IsFalse(database.Modified);
        }

        [TestMethod]
        public void NormalisationReturnsToOwnerThreadAndAllowsRescue()
        {
            Exception error = null;
            var thread = new Thread(() =>
            {
                try
                {
                    Assert.IsFalse(target.IsCurrent(), "A worker must not access the original target.");
                    using (var context = new WindowsFormsSynchronizationContext())
                    {
                        SynchronizationContext.SetSynchronizationContext(context);
                        var owner = new FaviconExtractorExt.AssignmentTarget(database, entry, () => active);
                        var task = FaviconExtractorExt.ExecuteNormalizeAndAssignAsync(owner, png,
                            "image/png", "https://example.test/icon.png", CancellationToken.None);
                        var elapsed = Stopwatch.StartNew();
                        while (!task.IsCompleted && elapsed.ElapsedMilliseconds < 5000)
                        {
                            Application.DoEvents();
                            Thread.Sleep(1);
                        }
                        Assert.IsTrue(task.IsCompleted, "Normalisation stalled.");
                        Assert.AreEqual(task.GetAwaiter().GetResult().AssignedUuid, entry.CustomIconUuid);
                        Assert.IsTrue(owner.IsCurrent(), "Our first write must allow a rescue icon.");
                        owner.Commit(png, CancellationToken.None);
                        Assert.IsTrue(database.Modified);
                    }
                }
                catch (Exception ex) { error = ex; }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.IsBackground = true;
            thread.Start();
            Assert.IsTrue(thread.Join(8000), "UI commit stalled.");
            if (error != null) throw error;
        }
    }
}
