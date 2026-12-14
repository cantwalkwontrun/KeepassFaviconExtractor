using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using FaviconExtractor.Networking;
using KeePass.Plugins;
using KeePassLib;

namespace FaviconExtractor
{
    public sealed class FaviconExtractorExt : Plugin
    {
        private IPluginHost host;
        private bool isExtractRunning;
        private CancellationTokenSource extractCancellationTokenSource;
        private Icon dialogIcon;
        private readonly object extractRunSync = new object();
        private ExtractionStatusForm activeExtractionStatusForm;
        private volatile bool isShuttingDown;
        private CancellationTokenSource diagnosticsShutdown;

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern bool DestroyIcon(IntPtr handle);

        public override bool Initialize(IPluginHost pluginHost)
        {
            if (pluginHost == null)
            {
                return false;
            }

            isShuttingDown = false;
            diagnosticsShutdown = new CancellationTokenSource();
            host = pluginHost;
            return true;
        }

        public override string UpdateUrl
        {
            get { return "https://raw.githubusercontent.com/cantwalkwontrun/KeepassFaviconExtractor/master/update.txt"; }
        }

        public override ToolStripMenuItem GetMenuItem(PluginMenuType type)
        {
            if (type == PluginMenuType.Main)
            {
                ToolStripMenuItem root = new ToolStripMenuItem("Favicon Extractor");
                // set small icon from Assets (if available)
                Image icon = LoadMenuIcon();
                if (icon != null)
                {
                    root.Image = icon;
                }

                root.DropDownItems.Add(CreateMenuItem("Extract website favicon", OnExtractFaviconClick));
                root.DropDownItems.Add(CreateMenuItem("Download missing database favicons...", OnDownloadMissingFaviconsClick));
                root.DropDownItems.Add(CreateMenuItem("Diagnostics", OnDiagnosticsMenuItemClick));
                return root;
            }

            if (type == PluginMenuType.Entry)
            {
                return CreateMenuItem("Extract website favicon", OnExtractFaviconClick, LoadMenuIcon());
            }

            return null;
        }

        public override void Terminate()
        {
            isShuttingDown = true;
            diagnosticsShutdown?.Cancel();
            diagnosticsShutdown?.Dispose();
            diagnosticsShutdown = null;
            RequestExtractionCancel();

            ExtractionStatusForm statusForm = null;
            lock (extractRunSync)
            {
                statusForm = activeExtractionStatusForm;
            }

            CloseStatusFormSafe(statusForm);
            host = null;
        }

        private void RequestExtractionCancel()
        {
            CancellationTokenSource cts = null;
            lock (extractRunSync)
            {
                cts = extractCancellationTokenSource;
            }

            if (cts != null && !cts.IsCancellationRequested)
            {
                cts.Cancel();
            }
        }

        private static void CloseStatusFormSafe(Form form)
        {
            if (form == null || form.IsDisposed)
            {
                return;
            }

            if (form.InvokeRequired)
            {
                form.BeginInvoke(new Action<Form>(CloseStatusFormSafe), form);
                return;
            }

            form.Close();
        }

        private void RegisterActiveStatusForm(ExtractionStatusForm statusForm)
        {
            lock (extractRunSync)
            {
                activeExtractionStatusForm = statusForm;
            }
        }

        private void UnregisterActiveStatusForm(ExtractionStatusForm statusForm)
        {
            lock (extractRunSync)
            {
                if (ReferenceEquals(activeExtractionStatusForm, statusForm))
                {
                    activeExtractionStatusForm = null;
                }
            }
        }

        private ToolStripMenuItem CreateMenuItem(string text, EventHandler onClick, Image icon = null)
        {
            ToolStripMenuItem item = new ToolStripMenuItem(text);
            if (icon != null)
            {
                item.Image = icon;
            }
            item.Click += onClick;
            return item;
        }

        private Image menuIcon;
        private Image LoadMenuIcon()
        {
            if (menuIcon != null)
                return menuIcon;

            // Prefer the embedded resource first (if it was packaged into the DLL).
            const string preferredFileName = "FaviconExtractorIcon_small.png";
            try
            {
                Assembly asm = Assembly.GetExecutingAssembly();
                string[] resources = asm.GetManifestResourceNames();
                string match = resources.FirstOrDefault(r => r.EndsWith(preferredFileName, StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrEmpty(match))
                {
                    using (Stream rs = asm.GetManifestResourceStream(match))
                    using (Image img = Image.FromStream(rs))
                    {
                        menuIcon = new Bitmap(img, new Size(16, 16));
                        return menuIcon;
                    }
                }
            }
            catch
            {
                // ignore and fall back to filesystem search
            }

            // If not embedded, search upward from several likely base directories and look for an Assets folder containing the preferred file.
            string assemblyDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? AppDomain.CurrentDomain.BaseDirectory;
            string[] baseDirs = new[] { assemblyDir, AppDomain.CurrentDomain.BaseDirectory, Directory.GetCurrentDirectory() };

            foreach (string baseDir in baseDirs)
            {
                try
                {
                    DirectoryInfo dir = new DirectoryInfo(baseDir);
                    int levels = 0;
                    while (dir != null && levels < 6)
                    {
                        string candidate = Path.Combine(dir.FullName, "Assets", preferredFileName);
                        if (File.Exists(candidate))
                        {
                            try
                            {
                                using (FileStream fs = File.OpenRead(candidate))
                                using (Image img = Image.FromStream(fs))
                                {
                                    menuIcon = new Bitmap(img, new Size(16, 16));
                                    return menuIcon;
                                }
                            }
                            catch
                            {
                                // fallthrough to continue searching
                            }
                        }

                        dir = dir.Parent;
                        levels++;
                    }
                }
                catch
                {
                    // ignore and try next baseDir
                }
            }

            return null;
        }

        private async void OnExtractFaviconClick(object sender, EventArgs e)
        {
            if (host == null || host.MainWindow == null)
            {
                return;
            }

            if (isExtractRunning)
            {
                return;
            }

            if (isShuttingDown)
            {
                return;
            }

            ExtractionStatusForm statusForm = new ExtractionStatusForm();
            Icon windowIcon = GetDialogIcon();
            if (windowIcon != null)
            {
                statusForm.Icon = windowIcon;
                statusForm.ShowIcon = true;
            }
            statusForm.PositionNearOwner(host.MainWindow as Form);
            statusForm.AttachCancelAction(() =>
            {
                RequestExtractionCancel();
            });
            statusForm.AttachRetryAction(() =>
            {
                if (isExtractRunning)
                {
                    return;
                }

                _ = RunExtractFaviconWorkflowAsync(statusForm);
            });
            RegisterActiveStatusForm(statusForm);
            statusForm.Show(host.MainWindow);

            await RunExtractFaviconWorkflowAsync(statusForm).ConfigureAwait(true);
        }

        private async System.Threading.Tasks.Task RunExtractFaviconWorkflowAsync(ExtractionStatusForm statusForm)
        {
            if (statusForm == null || statusForm.IsDisposed)
            {
                return;
            }

            if (host == null || host.MainWindow == null)
            {
                return;
            }

            if (isExtractRunning)
            {
                return;
            }

            isExtractRunning = true;
            extractCancellationTokenSource = new CancellationTokenSource();
            statusForm.BeginProgress();

            try
            {
                PwEntry[] selectedEntries = host.MainWindow.GetSelectedEntries();
                if (selectedEntries == null || selectedEntries.Length == 0)
                {
                    PwEntry selectedEntry = host.MainWindow.GetSelectedEntry(false);
                    if (selectedEntry != null)
                    {
                        selectedEntries = new[] { selectedEntry };
                    }
                }

                if (selectedEntries == null || selectedEntries.Length == 0)
                {
                    statusForm.AppendLineSafe(string.Empty);
                    statusForm.AppendLineSafe("Extraction failed.");
                    statusForm.AppendLineSafe("Reason: Select at least one entry first.");
                    statusForm.MarkFailed();
                    return;
                }

                CancellationToken cancellationToken = extractCancellationTokenSource.Token;
                PwDatabase runDatabase = host.Database;
                if (!TryValidateRunContext(runDatabase, out string contextReason))
                {
                    statusForm.AppendLineSafe("Extraction failed.");
                    statusForm.AppendLineSafe("Reason: " + contextReason);
                    statusForm.MarkFailed();
                    return;
                }

                var targets = selectedEntries.Select(entry => entry == null ? null : new AssignmentTarget(runDatabase, entry, ActiveDatabase)).ToArray();
                if (selectedEntries.Length == 1)
                {
                    PwEntry selectedEntry = selectedEntries[0];
                    string url = selectedEntry.Strings.ReadSafe(PwDefs.UrlField);
                    if (string.IsNullOrWhiteSpace(url)
                        && !TryGetAndroidPackage(selectedEntry, url, out string androidPackage))
                    {
                        using (PromptDialog dialog = new PromptDialog())
                        {
                            dialog.Icon = GetDialogIcon();
                            DialogResult promptResult = dialog.ShowDialog(host.MainWindow);
                            if (promptResult != DialogResult.OK)
                            {
                                statusForm.AppendLineSafe("Cancelled by user.");
                                statusForm.MarkCanceled();
                                return;
                            }
                            url = dialog.PromptedUrl;
                        }

                        if (string.IsNullOrWhiteSpace(url))
                        {
                            statusForm.AppendLineSafe(string.Empty);
                            statusForm.AppendLineSafe("Extraction failed.");
                            statusForm.AppendLineSafe("Reason: No URL was provided.");
                            statusForm.MarkFailed();
                            return;
                        }
                    }

                    AssignmentAttemptResult assignmentResult = await ProcessEntryExtractionAsync(
                        selectedEntry,
                        url,
                        cancellationToken,
                        statusForm.AppendLineSafe,
                        targets[0],
                        false,
                        false).ConfigureAwait(true);

                    cancellationToken.ThrowIfCancellationRequested();

                    if (assignmentResult.Success)
                    {
                        statusForm.SetAssignedIconPreview(assignmentResult.AssignedIconPngBytes);
                        if (!string.IsNullOrWhiteSpace(assignmentResult.WarningMessage))
                        {
                            statusForm.AppendLineSafe("Warning: " + assignmentResult.WarningMessage);
                        }
                        statusForm.AppendLineSafe(string.Empty);
                        statusForm.AppendLineSafe("Success: icon assigned.");
                        statusForm.MarkCompletedWithCountdown(3);
                        return;
                    }

                    statusForm.AppendLineSafe(string.Empty);
                    statusForm.AppendLineSafe("Extraction failed.");
                    if (!string.IsNullOrWhiteSpace(assignmentResult.FailureReason))
                    {
                        statusForm.AppendLineSafe("Reason: " + assignmentResult.FailureReason);
                    }

                    statusForm.MarkFailed();
                    return;
                }

                int totalAssigned = 0;
                int totalFailed = 0;
                int totalSkipped = 0;
                List<string> failedEntries = new List<string>();

                statusForm.AppendLineSafe(string.Format("Processing {0} selected entries...", selectedEntries.Length));
                statusForm.AppendLineSafe(string.Empty);

                for (int i = 0; i < selectedEntries.Length; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (!TryValidateRunContext(runDatabase, out string runningContextReason))
                    {
                        statusForm.AppendLineSafe(string.Empty);
                        statusForm.AppendLineSafe("Selection run stopped.");
                        statusForm.AppendLineSafe("Reason: " + runningContextReason);
                        statusForm.MarkFailed();
                        return;
                    }

                    PwEntry currentEntry = selectedEntries[i];
                    if (currentEntry == null)
                    {
                        totalSkipped++;
                        continue;
                    }

                    string entryTitle = currentEntry.Strings.ReadSafe(PwDefs.TitleField);
                    if (string.IsNullOrWhiteSpace(entryTitle))
                    {
                        entryTitle = "(untitled)";
                    }

                    string entryUrl = currentEntry.Strings.ReadSafe(PwDefs.UrlField);
                    if (string.IsNullOrWhiteSpace(entryUrl)
                        && !TryGetAndroidPackage(currentEntry, entryUrl, out string androidPackage))
                    {
                        totalSkipped++;
                        statusForm.AppendLineSafe(string.Format("[{0}/{1}] '{2}': Skipped (no URL configured).", i + 1, selectedEntries.Length, entryTitle));
                        statusForm.AppendLineSafe(string.Empty);
                        continue;
                    }

                    string displaySource = entryUrl;
                    if (string.IsNullOrWhiteSpace(displaySource)
                        && TryGetAndroidPackage(currentEntry, entryUrl, out string fallbackAndroidPackage))
                    {
                        displaySource = "androidapp://" + fallbackAndroidPackage;
                    }

                    statusForm.AppendLineSafe(string.Format("[{0}/{1}] Extracting favicon for '{2}' ({3})...", i + 1, selectedEntries.Length, entryTitle, displaySource));

                    AssignmentAttemptResult assignmentResult = await ProcessEntryExtractionAsync(
                        currentEntry,
                        entryUrl,
                        cancellationToken,
                        message => statusForm.AppendLineSafe("  -> " + message),
                        targets[i],
                        true,
                        false).ConfigureAwait(true);

                    if (assignmentResult.Success)
                    {
                        totalAssigned++;
                        statusForm.SetAssignedIconPreview(assignmentResult.AssignedIconPngBytes);
                        statusForm.AppendLineSafe(string.Format("  -> Success: Icon assigned to '{0}'.", entryTitle));
                    }
                    else
                    {
                        totalFailed++;
                        failedEntries.Add(entryTitle);
                        statusForm.AppendLineSafe(string.Format("  -> Error: {0}", assignmentResult.FailureReason));
                    }

                    statusForm.AppendLineSafe(string.Empty);
                }

                RefreshEntryListIcons(null);

                statusForm.AppendLineSafe("========================================");
                statusForm.AppendLineSafe(string.Format("Selection run finished: {0} assigned, {1} failed, {2} skipped.", totalAssigned, totalFailed, totalSkipped));
                if (failedEntries.Count > 0)
                {
                    statusForm.AppendLineSafe("Failed entries: " + BuildCroppedFailedEntriesText(failedEntries));
                }
                statusForm.AppendLineSafe("========================================");

                if (totalAssigned > 0)
                {
                    statusForm.MarkCompleted();
                }
                else
                {
                    statusForm.MarkFailed();
                }
                return;
            }
            catch (OperationCanceledException)
            {
                statusForm.AppendLineSafe("Cancelled. Icons already assigned have been retained.");
                statusForm.MarkCanceled();
            }
            catch (Exception ex)
            {
                statusForm.AppendLineSafe(string.Empty);
                statusForm.AppendLineSafe("Extraction failed.");
                statusForm.AppendLineSafe("Reason: " + ex.Message);
                statusForm.MarkFailed();
            }
            finally
            {
                if (extractCancellationTokenSource != null)
                {
                    extractCancellationTokenSource.Dispose();
                    extractCancellationTokenSource = null;
                }

                isExtractRunning = false;
                UnregisterActiveStatusForm(statusForm);
            }
        }

        private async void OnDownloadMissingFaviconsClick(object sender, EventArgs e)
        {
            if (host == null || host.MainWindow == null)
            {
                return;
            }

            if (isExtractRunning)
            {
                return;
            }

            if (isShuttingDown)
            {
                return;
            }

            ExtractionStatusForm statusForm = new ExtractionStatusForm();
            Icon windowIcon = GetDialogIcon();
            if (windowIcon != null)
            {
                statusForm.Icon = windowIcon;
                statusForm.ShowIcon = true;
            }

            statusForm.PositionNearOwner(host.MainWindow as Form);
            statusForm.AttachCancelAction(() =>
            {
                RequestExtractionCancel();
            });
            statusForm.AttachRetryAction(() =>
            {
                if (isExtractRunning || isShuttingDown)
                {
                    return;
                }

                _ = RunBulkDownloadMissingFaviconsWorkflowAsync(statusForm);
            });
            RegisterActiveStatusForm(statusForm);
            statusForm.Show(host.MainWindow);

            await RunBulkDownloadMissingFaviconsWorkflowAsync(statusForm).ConfigureAwait(true);
        }

        private async System.Threading.Tasks.Task RunBulkDownloadMissingFaviconsWorkflowAsync(ExtractionStatusForm statusForm)
        {
            if (statusForm == null || statusForm.IsDisposed)
            {
                return;
            }

            if (host == null || host.MainWindow == null)
            {
                return;
            }

            if (isExtractRunning)
            {
                return;
            }

            isExtractRunning = true;
            extractCancellationTokenSource = new CancellationTokenSource();
            statusForm.BeginProgress();

            int totalAssigned = 0;
            int totalFailed = 0;
            List<string> failedEntries = new List<string>();

            try
            {
                if (host.Database == null || !host.Database.IsOpen)
                {
                    statusForm.AppendLineSafe("Extraction failed.");
                    statusForm.AppendLineSafe("Reason: No database is currently open in KeePass.");
                    statusForm.MarkFailed();
                    return;
                }

                PwDatabase runDatabase = host.Database;
                CancellationToken cancellationToken = extractCancellationTokenSource.Token;

                if (!TryValidateRunContext(runDatabase, out string contextReason))
                {
                    statusForm.AppendLineSafe("Extraction failed.");
                    statusForm.AppendLineSafe("Reason: " + contextReason);
                    statusForm.MarkFailed();
                    return;
                }

                var allEntries = runDatabase.RootGroup.GetEntries(true);
                List<PwEntry> keyIconEntriesToProcess = new List<PwEntry>();
                List<PwEntry> anyBuiltInEntriesToProcess = new List<PwEntry>();
                int skippedWithCustomIcon = 0;
                int skippedNoOrInvalidUrl = 0;
                int skippedSearchDisabled = 0;

                foreach (PwEntry entry in allEntries)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (entry == null)
                    {
                        continue;
                    }

                    // Respect KeePass's effective/inherited search-enabled state for entries.
                    // If KeePass would exclude this entry from searches, skip it in the bulk operation.
                    if (!entry.GetSearchingEnabled())
                    {
                        skippedSearchDisabled++;
                        continue;
                    }

                    bool hasCustomIcon = entry.CustomIconUuid != null && !entry.CustomIconUuid.IsZero;
                    if (hasCustomIcon)
                    {
                        skippedWithCustomIcon++;
                        continue;
                    }

                    string entryUrl = entry.Strings.ReadSafe(PwDefs.UrlField);
                    if (!TryGetPublicHttpsUri(entryUrl, out _))
                    {
                        skippedNoOrInvalidUrl++;
                        continue;
                    }

                    anyBuiltInEntriesToProcess.Add(entry);
                    if (entry.IconId == PwIcon.Key)
                    {
                        keyIconEntriesToProcess.Add(entry);
                    }
                }

                if (anyBuiltInEntriesToProcess.Count == 0)
                {
                    statusForm.AppendLineSafe("Extraction failed.");
                    statusForm.AppendLineSafe("Reason: No entries without custom icons and with public HTTPS URLs were found.");
                    statusForm.AppendLineSafe(string.Format("Skipped entries: {0} with existing custom icon, {1} excluded from search, {2} without valid HTTPS URL.", skippedWithCustomIcon, skippedSearchDisabled, skippedNoOrInvalidUrl));
                    statusForm.MarkFailed();
                    return;
                }

                var targets = anyBuiltInEntriesToProcess.ToDictionary(entry => entry,
                    entry => new AssignmentTarget(runDatabase, entry, ActiveDatabase, true));
                bool replaceAnyKeePassBasedIcons;
                using (BulkDownloadConfirmationDialog confirmationDialog = new BulkDownloadConfirmationDialog(keyIconEntriesToProcess, anyBuiltInEntriesToProcess))
                {
                    Icon dialogWindowIcon = GetDialogIcon();
                    if (dialogWindowIcon != null)
                    {
                        confirmationDialog.Icon = dialogWindowIcon;
                        confirmationDialog.ShowIcon = true;
                    }

                    confirmationDialog.PositionNearOwner(host.MainWindow as Form);
                    DialogResult confirmationResult = confirmationDialog.ShowDialog(host.MainWindow);
                    if (confirmationResult != DialogResult.OK)
                    {
                        statusForm.MarkCompletedWithCountdown(0);
                        statusForm.Close();
                        return;
                    }

                    replaceAnyKeePassBasedIcons = confirmationDialog.ReplaceAnyKeePassBasedIcons;
                }

                List<PwEntry> entriesToProcess = replaceAnyKeePassBasedIcons
                    ? anyBuiltInEntriesToProcess
                    : keyIconEntriesToProcess;

                int skippedWithNonDefaultIcon = replaceAnyKeePassBasedIcons
                    ? 0
                    : (anyBuiltInEntriesToProcess.Count - keyIconEntriesToProcess.Count);

                if (entriesToProcess.Count == 0)
                {
                    statusForm.AppendLineSafe("Extraction failed.");
                    statusForm.AppendLineSafe("Reason: No entries matched the selected mode.");
                    statusForm.MarkFailed();
                    return;
                }

                statusForm.AppendLineSafe("Mode: " + (replaceAnyKeePassBasedIcons ? "Replace any KeePass based icons" : "Replace default 'Key' icons only"));
                statusForm.AppendLineSafe(string.Format("Found {0} eligible entries.", entriesToProcess.Count));
                statusForm.AppendLineSafe(string.Format("Skipped entries: {0} with existing custom icon, {1} excluded from search, {2} with non-default built-in icon, {3} without valid HTTPS URL.", skippedWithCustomIcon, skippedSearchDisabled, skippedWithNonDefaultIcon, skippedNoOrInvalidUrl));
                statusForm.AppendLineSafe("Safety: private/loopback or unresolved targets are blocked during icon fetch.");
                statusForm.AppendLineSafe(string.Empty);

                for (int i = 0; i < entriesToProcess.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (!TryValidateRunContext(runDatabase, out string runningContextReason))
                    {
                        statusForm.AppendLineSafe(string.Empty);
                        statusForm.AppendLineSafe("Bulk download stopped.");
                        statusForm.AppendLineSafe("Reason: " + runningContextReason);
                        statusForm.MarkFailed();
                        return;
                    }

                    PwEntry currentEntry = entriesToProcess[i];
                    string entryTitle = currentEntry.Strings.ReadSafe(PwDefs.TitleField);
                    string entryUrl = currentEntry.Strings.ReadSafe(PwDefs.UrlField);

                    statusForm.AppendLineSafe(string.Format("[{0}/{1}] Extracting favicon for '{2}' ({3})...", i + 1, entriesToProcess.Count, entryTitle, entryUrl));

                    AssignmentAttemptResult assignmentResult = await ProcessEntryExtractionAsync(
                        currentEntry,
                        entryUrl,
                        cancellationToken,
                        message => statusForm.AppendLineSafe("  -> " + message),
                        targets[currentEntry],
                        true,
                        true).ConfigureAwait(true);

                    if (assignmentResult.Success)
                    {
                        totalAssigned++;
                        statusForm.SetAssignedIconPreview(assignmentResult.AssignedIconPngBytes);
                        statusForm.AppendLineSafe(string.Format("  -> Success: Icon assigned to '{0}'.", entryTitle));
                    }
                    else
                    {
                        totalFailed++;
                        string failedEntryName = string.IsNullOrWhiteSpace(entryTitle) ? "(untitled)" : entryTitle;
                        failedEntries.Add(failedEntryName);
                        statusForm.AppendLineSafe(string.Format("  -> Error: {0}", assignmentResult.FailureReason));
                    }

                    statusForm.AppendLineSafe(string.Empty);
                }

                RefreshEntryListIcons(null);

                statusForm.AppendLineSafe("========================================");
                statusForm.AppendLineSafe(string.Format("Bulk download finished: {0} assigned, {1} failed.", totalAssigned, totalFailed));
                if (failedEntries.Count > 0)
                {
                    statusForm.AppendLineSafe("Failed entries: " + BuildCroppedFailedEntriesText(failedEntries));
                }
                statusForm.AppendLineSafe("========================================");

                if (totalAssigned > 0)
                {
                    statusForm.MarkCompleted();
                }
                else
                {
                    statusForm.MarkFailed();
                }
            }
            catch (OperationCanceledException)
            {
                RefreshEntryListIcons(null);
                statusForm.AppendLineSafe(string.Empty);
                statusForm.AppendLineSafe("Bulk download canceled by user.");
                statusForm.AppendLineSafe(string.Format("Progress: {0} favicons assigned.", totalAssigned));
                statusForm.MarkCanceled();
            }
            catch (Exception ex)
            {
                RefreshEntryListIcons(null);
                statusForm.AppendLineSafe(string.Empty);
                statusForm.AppendLineSafe("Extraction failed.");
                statusForm.AppendLineSafe("Reason: " + ex.Message);
                statusForm.MarkFailed();
            }
            finally
            {
                if (extractCancellationTokenSource != null)
                {
                    extractCancellationTokenSource.Dispose();
                    extractCancellationTokenSource = null;
                }

                isExtractRunning = false;
                UnregisterActiveStatusForm(statusForm);
            }
        }

        private static bool TryGetAndroidPackage(PwEntry entry, string entryUrl, out string packageName)
        {
            return AndroidAppIdentifier.TryGetPackage(
                entryUrl,
                entry == null ? null : entry.Strings.ReadSafe("AndroidApp1"),
                entry == null ? null : entry.Strings.ReadSafe("AndroidApp"),
                out packageName);
        }

        private async System.Threading.Tasks.Task<AssignmentAttemptResult> ProcessEntryExtractionAsync(
            PwEntry targetEntry,
            string entryUrl,
            CancellationToken cancellationToken,
            Action<string> onStatus,
            AssignmentTarget target,
            bool suppressEntrySelectionRefresh = false,
            bool enforceStrictNetworkSafety = false)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (target == null || !target.IsCurrent() || !ReferenceEquals(target.Entry, targetEntry))
            {
                return AssignmentAttemptResult.Fail(AssignmentTarget.Changed);
            }

            if (string.IsNullOrWhiteSpace(entryUrl))
            {
                if (!TryGetAndroidPackage(targetEntry, entryUrl, out string fallbackPackage))
                {
                    return AssignmentAttemptResult.Fail("No URL was provided.");
                }

                entryUrl = "androidapp://" + fallbackPackage;
            }

            if (TryGetAndroidPackage(targetEntry, entryUrl, out string androidPackage))
            {
                return await ProcessAndroidAppIconExtractionAsync(
                    targetEntry,
                    androidPackage,
                    cancellationToken,
                    onStatus,
                    target,
                    suppressEntrySelectionRefresh).ConfigureAwait(true);
            }

            HtmlFaviconDiscoveryResult result;

            if (TryGetDirectImageUrl(entryUrl, out Uri directImageUri))
            {
                onStatus?.Invoke("Direct image URL detected. Attempting to fetch...");

                FaviconCandidate directCandidate = new FaviconCandidate
                {
                    IconUri = directImageUri,
                    Source = "Direct URL",
                    RelAttribute = "icon",
                    Score = 100
                };

                result = new HtmlFaviconDiscoveryResult
                {
                    PageUri = new Uri(entryUrl),
                    Candidates = new List<FaviconCandidate> { directCandidate },
                    BestCandidate = directCandidate,
                    UsedFallback = false
                };
            }
            else
            {
                onStatus?.Invoke("Searching icon candidates...");
                result = await FaviconDiscoveryService
                    .DiscoverAsync(entryUrl, cancellationToken, onStatus)
                    .ConfigureAwait(true);
            }

            cancellationToken.ThrowIfCancellationRequested();

            if (result == null || result.Candidates == null || result.Candidates.Count == 0)
            {
                string failureReason = "No usable icon candidates were found.";
                if (result != null && !string.IsNullOrWhiteSpace(result.DiscoveryNote))
                {
                    failureReason = result.DiscoveryNote;
                }

                return AssignmentAttemptResult.Fail(failureReason);
            }

            onStatus?.Invoke("Downloading and assigning icon...");

            using (CancellationTokenSource assignmentTimeoutCts = new CancellationTokenSource(FaviconDiscoveryPreferences.AssignmentTimeout))
            using (CancellationTokenSource assignmentCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, assignmentTimeoutCts.Token))
            {
                try
                {
                    return await TryAssignCandidatesToEntryAsync(
                        targetEntry,
                        result.Candidates,
                        result.PageUri,
                        cancellationToken,
                        assignmentCts.Token,
                        new StringBuilder(),
                        onStatus,
                        target,
                        suppressEntrySelectionRefresh,
                        enforceStrictNetworkSafety).ConfigureAwait(true);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    return AssignmentAttemptResult.Fail("Timed out while downloading/assigning icon.");
                }
            }
        }

        private static string BuildCroppedFailedEntriesText(IReadOnlyList<string> failedEntries)
        {
            if (failedEntries == null || failedEntries.Count == 0)
            {
                return string.Empty;
            }

            const int maxLength = 250;
            string failedEntriesText = string.Join(", ", failedEntries);
            if (failedEntriesText.Length <= maxLength)
            {
                return failedEntriesText;
            }

            return failedEntriesText.Substring(0, maxLength - 3) + "...";
        }

        private bool TryValidateRunContext(PwDatabase expectedDatabase, out string reason)
        {
            reason = null;

            if (isShuttingDown)
            {
                reason = "Plugin is shutting down.";
                return false;
            }

            if (host == null)
            {
                reason = "Plugin host is not available.";
                return false;
            }

            PwDatabase activeDatabase = host.Database;
            if (expectedDatabase == null || activeDatabase == null || !activeDatabase.IsOpen)
            {
                reason = "KeePass database is no longer open.";
                return false;
            }

            if (!ReferenceEquals(activeDatabase, expectedDatabase))
            {
                reason = "Active KeePass database changed during bulk operation.";
                return false;
            }

            return true;
        }

        private static bool TryGetPublicHttpsUri(string urlText, out Uri parsedUri)
        {
            parsedUri = null;

            if (string.IsNullOrWhiteSpace(urlText))
            {
                return false;
            }

            if (!Uri.TryCreate(urlText.Trim(), UriKind.Absolute, out Uri candidateUri))
            {
                return false;
            }

            if (!string.Equals(candidateUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            parsedUri = candidateUri;
            return true;
        }

        private async void OnDiagnosticsMenuItemClick(object sender, EventArgs e)
        {
            if (host == null || host.MainWindow == null)
            {
                MessageBox.Show(
                    "Plugin host is not available.",
                    "FaviconExtractor",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
                return;
            }

            DiagnosticsProgressForm diagnosticsForm = new DiagnosticsProgressForm();
            Icon windowIcon = GetDialogIcon();
            if (windowIcon != null)
            {
                diagnosticsForm.Icon = windowIcon;
                diagnosticsForm.ShowIcon = true;
            }

            diagnosticsForm.PositionNearOwner(host.MainWindow as Form);
            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(diagnosticsShutdown.Token);
            FormClosedEventHandler closed = (s, args) => cancellation.Cancel();
            diagnosticsForm.FormClosed += closed;
            try
            {
                diagnosticsForm.Show(host.MainWindow);
                await FallbackDiagnosticsService
                    .RunAsync(cancellation.Token, diagnosticsForm.AppendLineSafe)
                    .ConfigureAwait(true);

                cancellation.Token.ThrowIfCancellationRequested();
                const string diagnosticAndroidPackage = "com.google.android.youtube";
                diagnosticsForm.AppendLineSafe(string.Empty);
                diagnosticsForm.AppendLineSafe("Testing Android app icon lookup for " + diagnosticAndroidPackage + "...");
                try
                {
                    AndroidAppIconProvider.LookupResult androidResult = await AndroidAppIconProvider
                        .LookupAsync(diagnosticAndroidPackage, cancellation.Token)
                        .ConfigureAwait(true);

                    if (androidResult != null && androidResult.Success)
                    {
                        diagnosticsForm.AppendLineSafe("Android app icon lookup succeeded.");
                    }
                    else
                    {
                        diagnosticsForm.AppendLineSafe("Android app icon lookup failed: "
                            + (androidResult != null && !string.IsNullOrWhiteSpace(androidResult.ErrorMessage)
                                ? androidResult.ErrorMessage
                                : "No icon was returned."));
                    }
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { return; }
                catch (Exception ex)
                {
                    diagnosticsForm.AppendLineSafe("Android app icon lookup failed with exception: " + ex.Message);
                }

                diagnosticsForm.MarkCompleted();
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            catch (Exception ex)
            {
                diagnosticsForm.MarkFailed(ex.Message);
            }
            finally
            {
                diagnosticsForm.FormClosed -= closed;
                cancellation.Dispose();
            }
        }

        private Icon GetDialogIcon()
        {
            if (dialogIcon != null)
            {
                return dialogIcon;
            }

            try
            {
                Image image = LoadMenuIcon();
                if (image == null)
                {
                    return null;
                }

                using (Bitmap bitmap = new Bitmap(image))
                {
                    IntPtr hIcon = bitmap.GetHicon();
                    try
                    {
                        using (Icon sourceIcon = Icon.FromHandle(hIcon))
                        {
                            dialogIcon = (Icon)sourceIcon.Clone();
                        }
                    }
                    finally
                    {
                        DestroyIcon(hIcon);
                    }
                }
            }
            catch
            {
                dialogIcon = null;
            }

            return dialogIcon;
        }

        private async System.Threading.Tasks.Task<AssignmentAttemptResult> TryAssignCandidatesToEntryAsync(
            PwEntry selectedEntry,
            IReadOnlyList<FaviconCandidate> candidates,
            Uri pageUri,
            CancellationToken userCancellationToken,
            CancellationToken cancellationToken,
            StringBuilder sb,
            Action<string> onStatus,
            AssignmentTarget target,
            bool suppressEntrySelectionRefresh = false,
            bool enforceStrictNetworkSafety = false)
        {
            if (!target.IsCurrent()) return AssignmentAttemptResult.Fail(AssignmentTarget.Changed);

            int maxAttempts = Math.Max(1, FaviconDiscoveryPreferences.MaxAssignmentAttempts);
            int attemptedCount = 0;
            bool hitAttemptLimit = false;

            if (candidates == null || candidates.Count == 0)
            {
                return AssignmentAttemptResult.Fail("No ranked icon candidates to assign.");
            }

            ReportStatus(onStatus, "Candidates found: " + candidates.Count);
            HashSet<string> attemptedUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool attemptedHtmlCandidate = false;
            Exception lastError = null;
            bool assigned = false;
            FaviconCandidate assignedCandidate = null;
            PwUuid assignedUuid = null;
            int assignedNormalizedPngSize = 0;
            byte[] assignedNormalizedPngBytes = null;
            int assignedCandidateIndex = -1;
            int highestFailedScoreBeforeAssignment = int.MinValue;

            for (int i = 0; i < candidates.Count; i++)
            {
                FaviconCandidate candidate = candidates[i];
                if (candidate == null || candidate.IconUri == null)
                {
                    continue;
                }

                string candidateUrl = candidate.IconUri.AbsoluteUri;
                if (!attemptedUrls.Add(candidateUrl))
                {
                    continue;
                }

                if (IsHtmlCandidate(candidate))
                {
                    attemptedHtmlCandidate = true;
                }

                if (IsUnsupportedForAssignment(candidate))
                {
                    sb.AppendLine("Candidate #" + (i + 1) + " skipped: unsupported image format for .NET Framework decoder.");
                    ReportStatus(onStatus, "Candidate #" + (i + 1) + " skipped (unsupported format).");
                    continue;
                }

                if (attemptedCount >= maxAttempts)
                {
                    hitAttemptLimit = true;
                    break;
                }

                try
                {
                    ReportStatus(onStatus, "Candidate #" + (i + 1) + " info: source="
                        + (string.IsNullOrWhiteSpace(candidate.Source) ? "unknown" : candidate.Source)
                        + ", type=" + (string.IsNullOrWhiteSpace(candidate.TypeAttribute) ? "(none)" : candidate.TypeAttribute)
                        + ", url=" + candidate.IconUri.AbsoluteUri);
                    ReportStatus(onStatus, "Trying candidate #" + (i + 1) + "...");
                    attemptedCount++;
                    cancellationToken.ThrowIfCancellationRequested();

                    if (enforceStrictNetworkSafety)
                    {
                        UriSafetyClassification safety = await NetworkSafety
                            .ClassifyUriSafetyAsync(candidate.IconUri, FaviconDiscoveryPreferences.FallbackProbeTimeout, cancellationToken)
                            .ConfigureAwait(true);
                        cancellationToken.ThrowIfCancellationRequested();

                        if (safety != UriSafetyClassification.Public)
                        {
                            throw new InvalidOperationException(safety == UriSafetyClassification.Unknown
                                ? "Candidate URL could not be validated as public."
                                : "Candidate URL resolves to private or loopback address.");
                        }
                    }

                    Stopwatch downloadStopwatch = Stopwatch.StartNew();
                    ReportStatus(onStatus, "Candidate #" + (i + 1) + " downloading...");
                    byte[] sourceBytes = await FaviconImageDownloader
                        .DownloadAsync(candidate.IconUri, cancellationToken, enforceStrictNetworkSafety)
                        .ConfigureAwait(true);
                    downloadStopwatch.Stop();
                    ReportStatus(onStatus, "Candidate #" + (i + 1) + " download completed (" + downloadStopwatch.ElapsedMilliseconds + "ms).");

                    bool candidateIsSvg = IsLikelySvgCandidate(candidate, sourceBytes);
                    if (candidateIsSvg)
                    {
                        ReportStatus(onStatus, "Candidate #" + (i + 1) + " identified as SVG source.");
                    }

                    Stopwatch normalizeAssignStopwatch = Stopwatch.StartNew();
                    ReportStatus(onStatus, "Candidate #" + (i + 1) + " normalizing/assigning...");
                    AssignmentExecutionResult assignedResult = await ExecuteNormalizeAndAssignAsync(
                        target,
                        sourceBytes,
                        candidate.TypeAttribute,
                        candidate.IconUri.AbsoluteUri,
                        cancellationToken).ConfigureAwait(true);
                    normalizeAssignStopwatch.Stop();
                    ReportStatus(onStatus, "Candidate #" + (i + 1) + " normalize/assign completed (" + normalizeAssignStopwatch.ElapsedMilliseconds + "ms).");

                    if (!suppressEntrySelectionRefresh)
                    {
                        RefreshEntryListIcons(selectedEntry);
                    }

                    assigned = true;
                    assignedCandidate = candidate;
                    assignedCandidateIndex = i + 1;
                    assignedNormalizedPngSize = assignedResult.NormalizedPng.Length;
                    assignedNormalizedPngBytes = assignedResult.NormalizedPng;
                    assignedUuid = assignedResult.AssignedUuid;
                    break;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    if (ex is TargetChangedException) return AssignmentAttemptResult.Fail(ex.Message);
                    lastError = ex;
                    highestFailedScoreBeforeAssignment = Math.Max(highestFailedScoreBeforeAssignment, candidate.Score);
                    ReportStatus(onStatus, "Candidate #" + (i + 1) + " failed: " + ex.GetType().Name + " - " + ex.Message);
                }
            }

            if (assigned)
            {
                bool shouldPostAssignmentRescue = ShouldAttemptPostAssignmentRescue(
                    attemptedHtmlCandidate,
                    pageUri,
                    assignedCandidate,
                    highestFailedScoreBeforeAssignment);

                if (shouldPostAssignmentRescue)
                {
                    ReportStatus(onStatus, "Checking rescue candidates...");
                    List<FaviconCandidate> rescueCandidates = await TryDiscoverExternalRescueCandidatesAsync(pageUri, cancellationToken, sb, onStatus).ConfigureAwait(true);
                    List<FaviconCandidate> mergedRescueChain = BuildMergedRescueChain(candidates, rescueCandidates, attemptedUrls);

                    if (mergedRescueChain.Count > 0)
                    {
                        sb.AppendLine("Assigned candidate is tiny/unknown after higher-ranked failures; trying external rescue candidates.");

                        for (int i = 0; i < mergedRescueChain.Count; i++)
                        {
                            FaviconCandidate candidate = mergedRescueChain[i];
                            if (candidate == null || candidate.IconUri == null)
                            {
                                continue;
                            }

                            string candidateUrl = candidate.IconUri.AbsoluteUri;
                            if (!attemptedUrls.Add(candidateUrl))
                            {
                                continue;
                            }

                            if (IsUnsupportedForAssignment(candidate))
                            {
                                sb.AppendLine("Rescue candidate #" + (i + 1) + " skipped: unsupported image format for .NET Framework decoder.");
                                ReportStatus(onStatus, "Rescue candidate #" + (i + 1) + " skipped (unsupported format).");
                                continue;
                            }

                            if (attemptedCount >= maxAttempts)
                            {
                                hitAttemptLimit = true;
                                break;
                            }

                            try
                            {
                                ReportStatus(onStatus, "Rescue candidate #" + (i + 1) + " info: source="
                                    + (string.IsNullOrWhiteSpace(candidate.Source) ? "unknown" : candidate.Source)
                                    + ", type=" + (string.IsNullOrWhiteSpace(candidate.TypeAttribute) ? "(none)" : candidate.TypeAttribute)
                                    + ", url=" + candidate.IconUri.AbsoluteUri);
                                ReportStatus(onStatus, "Trying rescue candidate #" + (i + 1) + "...");
                                attemptedCount++;
                                cancellationToken.ThrowIfCancellationRequested();

                                if (enforceStrictNetworkSafety)
                                {
                                    UriSafetyClassification rescueSafety = await NetworkSafety
                                        .ClassifyUriSafetyAsync(candidate.IconUri, FaviconDiscoveryPreferences.FallbackProbeTimeout, cancellationToken)
                                        .ConfigureAwait(true);
                                    cancellationToken.ThrowIfCancellationRequested();

                                    if (rescueSafety != UriSafetyClassification.Public)
                                    {
                                        throw new InvalidOperationException(rescueSafety == UriSafetyClassification.Unknown
                                            ? "Rescue candidate URL could not be validated as public."
                                            : "Rescue candidate URL resolves to private or loopback address.");
                                    }
                                }

                                Stopwatch downloadStopwatch = Stopwatch.StartNew();
                                ReportStatus(onStatus, "Rescue candidate #" + (i + 1) + " downloading...");
                                byte[] sourceBytes = await FaviconImageDownloader
                                    .DownloadAsync(candidate.IconUri, cancellationToken, enforceStrictNetworkSafety)
                                    .ConfigureAwait(true);
                                downloadStopwatch.Stop();
                                ReportStatus(onStatus, "Rescue candidate #" + (i + 1) + " download completed (" + downloadStopwatch.ElapsedMilliseconds + "ms).");

                                bool rescueCandidateIsSvg = IsLikelySvgCandidate(candidate, sourceBytes);
                                if (rescueCandidateIsSvg)
                                {
                                    ReportStatus(onStatus, "Rescue candidate #" + (i + 1) + " identified as SVG source.");
                                }

                                Stopwatch normalizeAssignStopwatch = Stopwatch.StartNew();
                                ReportStatus(onStatus, "Rescue candidate #" + (i + 1) + " normalizing/assigning...");
                                AssignmentExecutionResult assignedResult = await ExecuteNormalizeAndAssignAsync(
                                    target,
                                    sourceBytes,
                                    candidate.TypeAttribute,
                                    candidate.IconUri.AbsoluteUri,
                                    cancellationToken).ConfigureAwait(true);
                                normalizeAssignStopwatch.Stop();
                                ReportStatus(onStatus, "Rescue candidate #" + (i + 1) + " normalize/assign completed (" + normalizeAssignStopwatch.ElapsedMilliseconds + "ms).");

                                if (!suppressEntrySelectionRefresh)
                                {
                                    RefreshEntryListIcons(selectedEntry);
                                }

                                sb.AppendLine("Assigned custom icon to entry.");
                                sb.AppendLine("Initially assigned from candidate #" + assignedCandidateIndex + ": " + assignedCandidate.IconUri);
                                sb.AppendLine("Replaced with rescue candidate #" + (i + 1) + ": " + candidate.IconUri);
                                sb.AppendLine("Assigned icon UUID: " + assignedResult.AssignedUuid);
                                sb.AppendLine("Normalized PNG size: " + assignedResult.NormalizedPng.Length + " bytes");
                                sb.AppendLine();
                                ReportStatus(onStatus, "Assigned from rescue candidate #" + (i + 1) + ".");
                                if (rescueCandidateIsSvg)
                                {
                                    ReportStatus(onStatus, "Assigned icon came from SVG conversion.");
                                }
                                return AssignmentAttemptResult.SuccessResult(assignedResult.NormalizedPng);
                            }
                            catch (OperationCanceledException)
                            {
                                if (!userCancellationToken.IsCancellationRequested && assignedNormalizedPngBytes != null)
                                {
                                    ReportStatus(onStatus, "Rescue canceled/timed out. Keeping assigned icon.");
                                    return AssignmentAttemptResult.SuccessResult(
                                        assignedNormalizedPngBytes,
                                        "Rescue attempt timed out or was canceled; kept initially assigned icon.");
                                }

                                throw;
                            }
                            catch (Exception ex)
                            {
                                if (ex is TargetChangedException) return AssignmentAttemptResult.Fail(ex.Message);
                                lastError = ex;
                                ReportStatus(onStatus, "Rescue candidate #" + (i + 1) + " failed: " + ex.GetType().Name + " - " + ex.Message);
                            }
                        }
                    }
                    else
                    {
                        sb.AppendLine("No additional external rescue candidates were available.");
                    }
                }

                sb.AppendLine("Assigned custom icon to entry.");
                sb.AppendLine("Assigned from candidate #" + assignedCandidateIndex + ": " + assignedCandidate.IconUri);
                sb.AppendLine("Assigned icon UUID: " + assignedUuid);
                sb.AppendLine("Normalized PNG size: " + assignedNormalizedPngSize + " bytes");
                sb.AppendLine();
                ReportStatus(onStatus, "Assigned from candidate #" + assignedCandidateIndex + ".");
                return AssignmentAttemptResult.SuccessResult(assignedNormalizedPngBytes);
            }

            if (ShouldAttemptExternalRescue(attemptedHtmlCandidate, pageUri))
            {
                ReportStatus(onStatus, "Checking rescue candidates...");
                List<FaviconCandidate> rescueCandidates = await TryDiscoverExternalRescueCandidatesAsync(pageUri, cancellationToken, sb, onStatus).ConfigureAwait(true);
                List<FaviconCandidate> mergedRescueChain = BuildMergedRescueChain(candidates, rescueCandidates, attemptedUrls);

                if (mergedRescueChain.Count > 0)
                {
                    sb.AppendLine("Primary HTML candidates failed during assignment; trying external rescue candidates.");

                    for (int i = 0; i < mergedRescueChain.Count; i++)
                    {
                        FaviconCandidate candidate = mergedRescueChain[i];
                        if (candidate == null || candidate.IconUri == null)
                        {
                            continue;
                        }

                        string candidateUrl = candidate.IconUri.AbsoluteUri;
                        if (!attemptedUrls.Add(candidateUrl))
                        {
                            continue;
                        }

                        if (IsUnsupportedForAssignment(candidate))
                        {
                            sb.AppendLine("Rescue candidate #" + (i + 1) + " skipped: unsupported image format for .NET Framework decoder.");
                            ReportStatus(onStatus, "Rescue candidate #" + (i + 1) + " skipped (unsupported format).");
                            continue;
                        }

                        if (attemptedCount >= maxAttempts)
                        {
                            hitAttemptLimit = true;
                            break;
                        }

                        try
                        {
                            ReportStatus(onStatus, "Rescue candidate #" + (i + 1) + " info: source="
                                + (string.IsNullOrWhiteSpace(candidate.Source) ? "unknown" : candidate.Source)
                                + ", type=" + (string.IsNullOrWhiteSpace(candidate.TypeAttribute) ? "(none)" : candidate.TypeAttribute)
                                + ", url=" + candidate.IconUri.AbsoluteUri);
                            ReportStatus(onStatus, "Trying rescue candidate #" + (i + 1) + "...");
                            attemptedCount++;
                            cancellationToken.ThrowIfCancellationRequested();

                            Stopwatch downloadStopwatch = Stopwatch.StartNew();
                            ReportStatus(onStatus, "Rescue candidate #" + (i + 1) + " downloading...");
                            byte[] sourceBytes = await FaviconImageDownloader
                                .DownloadAsync(candidate.IconUri, cancellationToken)
                                .ConfigureAwait(true);
                            downloadStopwatch.Stop();
                            ReportStatus(onStatus, "Rescue candidate #" + (i + 1) + " download completed (" + downloadStopwatch.ElapsedMilliseconds + "ms).");

                            bool rescueCandidateIsSvg = IsLikelySvgCandidate(candidate, sourceBytes);
                            if (rescueCandidateIsSvg)
                            {
                                ReportStatus(onStatus, "Rescue candidate #" + (i + 1) + " identified as SVG source.");
                            }

                            Stopwatch normalizeAssignStopwatch = Stopwatch.StartNew();
                            ReportStatus(onStatus, "Rescue candidate #" + (i + 1) + " normalizing/assigning...");
                            AssignmentExecutionResult assignedResult = await ExecuteNormalizeAndAssignAsync(
                                target,
                                sourceBytes,
                                candidate.TypeAttribute,
                                candidate.IconUri.AbsoluteUri,
                                cancellationToken).ConfigureAwait(true);
                            normalizeAssignStopwatch.Stop();
                            ReportStatus(onStatus, "Rescue candidate #" + (i + 1) + " normalize/assign completed (" + normalizeAssignStopwatch.ElapsedMilliseconds + "ms).");

                            if (!suppressEntrySelectionRefresh) RefreshEntryListIcons(selectedEntry);

                            sb.AppendLine("Assigned custom icon to entry.");
                            sb.AppendLine("Assigned from rescue candidate #" + (i + 1) + ": " + candidate.IconUri);
                            sb.AppendLine("Assigned icon UUID: " + assignedResult.AssignedUuid);
                            sb.AppendLine("Normalized PNG size: " + assignedResult.NormalizedPng.Length + " bytes");
                            sb.AppendLine();
                            ReportStatus(onStatus, "Assigned from rescue candidate #" + (i + 1) + ".");
                            if (rescueCandidateIsSvg)
                            {
                                ReportStatus(onStatus, "Assigned icon came from SVG conversion.");
                            }
                            return AssignmentAttemptResult.SuccessResult(assignedResult.NormalizedPng);
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            if (ex is TargetChangedException) return AssignmentAttemptResult.Fail(ex.Message);
                            lastError = ex;
                            ReportStatus(onStatus, "Rescue candidate #" + (i + 1) + " failed: " + ex.GetType().Name + " - " + ex.Message);
                        }
                    }
                }
                else
                {
                    sb.AppendLine("Primary HTML candidates failed and no additional external rescue candidates were available.");
                }
            }

            sb.AppendLine("Assignment failed: all candidates failed.");
            sb.AppendLine();

            if (hitAttemptLimit)
            {
                ReportStatus(onStatus, "Attempt limit reached.");
                return AssignmentAttemptResult.Fail("Reached assignment attempt limit (" + maxAttempts + ").");
            }

            return AssignmentAttemptResult.Fail(lastError != null ? lastError.Message : "All candidate downloads failed.");
        }

        private sealed class TargetChangedException : InvalidOperationException
        {
            internal TargetChangedException() : base(AssignmentTarget.Changed) { }
        }

        // Capture before any download or confirmation dialog. Only the originating KeePass
        // thread may read or write the database, including during a later rescue attempt.
        internal sealed class AssignmentTarget
        {
            internal const string Changed = "Database or entry changed during extraction. Please try again.";
            private readonly int ownerThread = Thread.CurrentThread.ManagedThreadId;
            private readonly Func<PwDatabase> activeDatabase;
            private readonly PwDatabase database;
            private readonly PwGroup root, parent;
            private readonly PwIcon builtIn;
            private readonly KeePassLib.Security.ProtectedString url, androidApp, androidApp1;
            private readonly bool bulk;
            private PwUuid customIcon;
            internal PwEntry Entry { get; }

            internal AssignmentTarget(PwDatabase database, PwEntry entry, Func<PwDatabase> activeDatabase, bool bulk = false)
            {
                this.database = database;
                this.activeDatabase = activeDatabase;
                this.bulk = bulk;
                root = database.RootGroup;
                Entry = entry;
                parent = entry.ParentGroup;
                builtIn = entry.IconId;
                customIcon = entry.CustomIconUuid;
                url = entry.Strings.Get(PwDefs.UrlField);
                androidApp = entry.Strings.Get("AndroidApp");
                androidApp1 = entry.Strings.Get("AndroidApp1");
            }

            internal bool IsCurrent()
            {
                return ownerThread == Thread.CurrentThread.ManagedThreadId &&
                    ReferenceEquals(database, activeDatabase()) && database.IsOpen &&
                    ReferenceEquals(root, database.RootGroup) && ReferenceEquals(Entry.ParentGroup, parent) &&
                    ReferenceEquals(root.FindEntry(Entry.Uuid, true), Entry) &&
                    (!bulk || Entry.GetSearchingEnabled()) &&
                    builtIn == Entry.IconId && Equals(customIcon, Entry.CustomIconUuid) &&
                    ReferenceEquals(url, Entry.Strings.Get(PwDefs.UrlField)) &&
                    ReferenceEquals(androidApp, Entry.Strings.Get("AndroidApp")) &&
                    ReferenceEquals(androidApp1, Entry.Strings.Get("AndroidApp1"));
            }

            internal AssignmentExecutionResult Commit(byte[] png, CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!IsCurrent()) throw new TargetChangedException();
                cancellationToken.ThrowIfCancellationRequested();
                customIcon = KeePassIconAssigner.AssignNormalizedPngToEntry(database, Entry, png);
                return new AssignmentExecutionResult { NormalizedPng = png, AssignedUuid = customIcon };
            }
        }

        private PwDatabase ActiveDatabase() => isShuttingDown ? null : host?.Database;

        internal static async System.Threading.Tasks.Task<AssignmentExecutionResult> ExecuteNormalizeAndAssignAsync(
            AssignmentTarget target,
            byte[] sourceBytes,
            string typeAttribute,
            string iconUrl,
            CancellationToken cancellationToken)
        {
            // Decoding, including SVG's STA work, stays off the UI thread. Resume on
            // the captured UI context for the short, validated KeePass mutation.
            byte[] png;
            try
            {
                png = await System.Threading.Tasks.Task.Run(() =>
                    IconNormalizer.NormalizeToPng(sourceBytes, typeAttribute, iconUrl, cancellationToken),
                    cancellationToken).ConfigureAwait(true);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { throw new InvalidOperationException("Normalize failed: " + ex.Message, ex); }

            return target.Commit(png, cancellationToken);
        }

        private async System.Threading.Tasks.Task<AssignmentAttemptResult> ProcessAndroidAppIconExtractionAsync(
            PwEntry targetEntry,
            string packageName,
            CancellationToken cancellationToken,
            Action<string> onStatus,
            AssignmentTarget target,
            bool suppressEntrySelectionRefresh)
        {
            ReportStatus(onStatus, "Android app identifier detected: " + packageName);
            ReportStatus(onStatus, "Looking up Android app icon...");

            AndroidAppIconProvider.LookupResult lookup = await AndroidAppIconProvider
                .LookupAsync(packageName, cancellationToken)
                .ConfigureAwait(true);

            cancellationToken.ThrowIfCancellationRequested();
            if (lookup == null || !lookup.Success || lookup.IconBytes == null || lookup.IconBytes.Length == 0)
            {
                return AssignmentAttemptResult.Fail(lookup != null && !string.IsNullOrWhiteSpace(lookup.ErrorMessage)
                    ? lookup.ErrorMessage
                    : "Android app icon could not be retrieved.");
            }

            ReportStatus(onStatus, "Assigning normalized Android app icon...");
            if (!target.IsCurrent()) return AssignmentAttemptResult.Fail(AssignmentTarget.Changed);
            var assignedResult = target.Commit(lookup.IconBytes, cancellationToken);

            if (!suppressEntrySelectionRefresh)
            {
                RefreshEntryListIcons(targetEntry);
            }

            ReportStatus(onStatus, "Android app icon assigned.");
            return AssignmentAttemptResult.SuccessResult(assignedResult.NormalizedPng);
        }

        private static bool ShouldAttemptExternalRescue(bool attemptedHtmlCandidate, Uri pageUri)
        {
            return attemptedHtmlCandidate && pageUri != null;
        }

        internal sealed class AssignmentExecutionResult
        {
            public byte[] NormalizedPng { get; set; }
            public PwUuid AssignedUuid { get; set; }
        }

        private static bool ShouldAttemptPostAssignmentRescue(bool attemptedHtmlCandidate, Uri pageUri, FaviconCandidate assignedCandidate, int highestFailedScoreBeforeAssignment)
        {
            if (!ShouldAttemptExternalRescue(attemptedHtmlCandidate, pageUri))
            {
                return false;
            }

            if (assignedCandidate == null)
            {
                return false;
            }

            bool assignedLooksTinyOrUnknown = !assignedCandidate.BestSize.HasValue
                || Math.Max(assignedCandidate.BestSize.Value.Width, assignedCandidate.BestSize.Value.Height) <= 32;

            if (!assignedLooksTinyOrUnknown)
            {
                return false;
            }

            return highestFailedScoreBeforeAssignment > assignedCandidate.Score;
        }

        private static async System.Threading.Tasks.Task<List<FaviconCandidate>> TryDiscoverExternalRescueCandidatesAsync(Uri pageUri, CancellationToken cancellationToken, StringBuilder sb, Action<string> onStatus)
        {
            if (pageUri == null)
            {
                return new List<FaviconCandidate>();
            }

            try
            {
                using (CancellationTokenSource timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(6)))
                using (CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token))
                {
                    List<FaviconCandidate> externalCandidates = await ExternalFaviconServiceDiscoverer
                        .DiscoverAsync(pageUri, cts.Token)
                        .ConfigureAwait(false);

                    return externalCandidates ?? new List<FaviconCandidate>();
                }
            }
            catch (OperationCanceledException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                sb.AppendLine("External rescue discovery timed out.");
                ReportStatus(onStatus, "Rescue discovery timed out.");
                return new List<FaviconCandidate>();
            }
            catch (Exception ex)
            {
                sb.AppendLine("External rescue discovery failed: " + ex.Message);
                ReportStatus(onStatus, "Rescue discovery failed.");
                return new List<FaviconCandidate>();
            }
        }

        private static void ReportStatus(Action<string> onStatus, string line)
        {
            if (onStatus != null && !string.IsNullOrWhiteSpace(line))
            {
                onStatus(line);
            }
        }

        private static List<FaviconCandidate> BuildMergedRescueChain(IReadOnlyList<FaviconCandidate> currentCandidates, IReadOnlyList<FaviconCandidate> rescueCandidates, ISet<string> attemptedUrls)
        {
            IEnumerable<FaviconCandidate> merged = EnumerateCandidates(currentCandidates)
                .Concat(EnumerateCandidates(rescueCandidates));

            return merged
                .Where(c => c != null && c.IconUri != null)
                .GroupBy(c => c.IconUri.AbsoluteUri, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.OrderByDescending(c => c.Score).First())
                .OrderByDescending(c => c.Score)
                .ThenBy(c => c.IconUri.AbsoluteUri, StringComparer.OrdinalIgnoreCase)
                .Where(c => attemptedUrls == null || !attemptedUrls.Contains(c.IconUri.AbsoluteUri))
                .ToList();
        }

        private static IEnumerable<FaviconCandidate> EnumerateCandidates(IReadOnlyList<FaviconCandidate> candidates)
        {
            return candidates ?? Enumerable.Empty<FaviconCandidate>();
        }

        private static bool IsHtmlCandidate(FaviconCandidate candidate)
        {
            return candidate != null
                && string.Equals(candidate.Source, "html-link", StringComparison.OrdinalIgnoreCase);
        }

        private void RefreshEntryListIcons(PwEntry selectedEntry)
        {
            if (host == null || host.MainWindow == null)
            {
                return;
            }

            try
            {
                var mainWindow = host.MainWindow;
                var activeDocument = mainWindow.DocumentManager != null ? mainWindow.DocumentManager.ActiveDocument : null;
                PwGroup selectedGroup = mainWindow.GetSelectedGroup();
                PwGroup entrySourceGroup = selectedEntry != null ? selectedEntry.ParentGroup : null;
                if (entrySourceGroup == null)
                {
                    entrySourceGroup = selectedGroup;
                }

                if (activeDocument != null)
                {
                    mainWindow.UpdateUI(false, activeDocument, true, selectedGroup, true, entrySourceGroup, true);
                }

                MethodInfo updateImageLists = mainWindow.GetType().GetMethod(
                    "UpdateImageLists",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                    null,
                    new[] { typeof(bool) },
                    null);
                if (updateImageLists != null)
                {
                    updateImageLists.Invoke(mainWindow, new object[] { true });
                }

                mainWindow.RefreshEntriesList();

                MethodInfo selectEntry = mainWindow.GetType().GetMethod(
                    "SelectEntry",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                    null,
                    new[] { typeof(PwEntry), typeof(bool), typeof(bool), typeof(bool), typeof(bool) },
                    null);
                if (selectEntry != null && selectedEntry != null)
                {
                    selectEntry.Invoke(mainWindow, new object[] { selectedEntry, true, false, true, true });
                }
            }
            catch
            {
                host.MainWindow.RefreshEntriesList();
            }
        }

        private static bool IsUnsupportedForAssignment(FaviconCandidate candidate)
        {
            if (candidate == null)
            {
                return true;
            }

            string type = candidate.TypeAttribute;
            if (!string.IsNullOrWhiteSpace(type) && type.IndexOf("image/avif", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }

            string url = candidate.IconUri != null ? candidate.IconUri.AbsoluteUri : string.Empty;
            return !string.IsNullOrWhiteSpace(url) && url.EndsWith(".avif", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsLikelySvgCandidate(FaviconCandidate candidate, byte[] sourceBytes)
        {
            return sourceBytes != null && sourceBytes.Length > 0 && IconNormalizer.IsSvg(
                candidate == null ? null : candidate.TypeAttribute,
                candidate == null || candidate.IconUri == null ? null : candidate.IconUri.AbsoluteUri, sourceBytes);
        }

        private static string FormatCandidate(FaviconCandidate candidate)
        {
            string size = candidate.BestSize.HasValue
                ? candidate.BestSize.Value.Width + "x" + candidate.BestSize.Value.Height
                : "unknown";

            string mimeType = string.IsNullOrWhiteSpace(candidate.TypeAttribute)
                ? "(none)"
                : candidate.TypeAttribute;

            return "score=" + candidate.Score
                + ", source='" + (string.IsNullOrWhiteSpace(candidate.Source) ? "unknown" : candidate.Source) + "'"
                + ", rel='" + candidate.RelAttribute + "'"
                + ", type='" + mimeType + "'"
                + ", size=" + size
                + ", url=" + candidate.IconUri;
        }

        private bool TryGetDirectImageUrl(string url, out Uri directImageUri)
        {
            directImageUri = null;

            try
            {
                if (string.IsNullOrWhiteSpace(url))
                {
                    return false;
                }

                // Create URI to parse the URL
                Uri uri = new Uri(url);
                // Get the absolute URL in lowercase for comparison
                string absolute = uri.AbsoluteUri.ToLowerInvariant();

                // Check if URL ends with a supported image extension (before query string)
                // This matches the same extensions defined in FaviconDiscoveryPreferences
                foreach (string ext in FaviconDiscoveryPreferences.SupportedImageExtensions)
                {
                    if (absolute.EndsWith(ext))
                    {
                        directImageUri = uri;
                        return true;
                    }
                }

                return false;
            }
            catch
            {
                // If URL parsing fails, it's not a direct image URL
                return false;
            }
        }

        private sealed class AssignmentAttemptResult
        {
            public bool Success { get; private set; }
            public string FailureReason { get; private set; }
            public byte[] AssignedIconPngBytes { get; private set; }
            public string WarningMessage { get; private set; }

            private AssignmentAttemptResult()
            {
            }

            public static AssignmentAttemptResult SuccessResult(byte[] assignedIconPngBytes, string warningMessage = null)
            {
                return new AssignmentAttemptResult
                {
                    Success = true,
                    AssignedIconPngBytes = assignedIconPngBytes,
                    WarningMessage = warningMessage
                };
            }

            public static AssignmentAttemptResult Fail(string failureReason)
            {
                return new AssignmentAttemptResult
                {
                    Success = false,
                    FailureReason = failureReason
                };
            }
        }

        // Register once per window, after all child controls exist. Fluent Theme
        // uses KeePass's WindowAdded event to style and track open dialogs.
        private abstract class ExtractorWindow : Form, KeePass.UI.IGwmWindow
        {
            private bool registered;
            public bool CanCloseWithoutDataLoss => true;

            protected override void OnLoad(EventArgs e)
            {
                if (!registered)
                {
                    registered = true;
                    KeePass.UI.GlobalWindowManager.AddWindow(this, this);
                }
                base.OnLoad(e);
            }

            private void Unregister()
            {
                if (!registered) return;
                registered = false;
                KeePass.UI.GlobalWindowManager.RemoveWindow(this);
            }

            protected override void OnFormClosed(FormClosedEventArgs e)
            {
                Unregister();
                base.OnFormClosed(e);
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing) Unregister();
                base.Dispose(disposing);
            }
        }

        private sealed class PromptDialog : ExtractorWindow
        {
            private readonly TextBox urlTextBox;
            public string PromptedUrl { get; private set; }

            public PromptDialog()
            {
                Text = "Extract Favicon";
                Font = SystemFonts.MessageBoxFont;
                AutoScaleMode = AutoScaleMode.Font;
                AutoSize = true;
                AutoSizeMode = AutoSizeMode.GrowAndShrink;
                ShowInTaskbar = false;
                StartPosition = FormStartPosition.CenterParent;
                FormBorderStyle = FormBorderStyle.FixedDialog;
                MaximizeBox = false;
                MinimizeBox = false;

                var layout = new TableLayoutPanel
                {
                    AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                    ColumnCount = 1, Dock = DockStyle.Fill, Padding = new Padding(14)
                };
                Label promptLabel = new Label
                {
                    Text = "Enter a URL for the icon (e.g. https://example.com).",
                    AutoSize = true,
                    Margin = new Padding(0, 0, 0, 8)
                };

                urlTextBox = new TextBox
                {
                    AccessibleName = "Icon URL",
                    MinimumSize = new Size(380, 0),
                    Margin = Padding.Empty,
                    Dock = DockStyle.Fill
                };

                Button okButton = new Button
                {
                    Text = "OK",
                    DialogResult = DialogResult.OK,
                    AutoSize = true, MinimumSize = new Size(84, 28)
                };
                okButton.Click += (s, e) => OnOkClick();

                Button cancelButton = new Button
                {
                    Text = "Cancel",
                    DialogResult = DialogResult.Cancel,
                    AutoSize = true, MinimumSize = new Size(84, 28),
                    Margin = new Padding(3, 3, 0, 3)
                };

                var buttons = new FlowLayoutPanel
                {
                    AutoSize = true, WrapContents = false, Anchor = AnchorStyles.Right,
                    Margin = new Padding(0, 12, 0, 0)
                };
                buttons.Controls.Add(okButton);
                buttons.Controls.Add(cancelButton);
                layout.Controls.Add(promptLabel);
                layout.Controls.Add(urlTextBox);
                layout.Controls.Add(buttons);
                Controls.Add(layout);
                ActiveControl = urlTextBox;

                AcceptButton = okButton;
                CancelButton = cancelButton;
            }

            private void OnOkClick()
            {
                PromptedUrl = urlTextBox.Text.Trim();
                DialogResult = DialogResult.OK;
                Close();
            }
        }

        private sealed class BulkDownloadConfirmationDialog : ExtractorWindow
        {
            private readonly IReadOnlyList<PwEntry> keyEntries;
            private readonly IReadOnlyList<PwEntry> anyBuiltInEntries;
            private readonly RadioButton keyOnlyRadio;
            private readonly RadioButton anyBuiltInRadio;
            private readonly Label countLabel;
            private readonly TextBox entriesTextBox;

            public bool ReplaceAnyKeePassBasedIcons { get; private set; }

            public BulkDownloadConfirmationDialog(IReadOnlyList<PwEntry> keyEntries, IReadOnlyList<PwEntry> anyBuiltInEntries)
            {
                this.keyEntries = keyEntries ?? Array.Empty<PwEntry>();
                this.anyBuiltInEntries = anyBuiltInEntries ?? Array.Empty<PwEntry>();

                Text = "Bulk Favicon Download";
                Width = 680;
                Height = 460;
                StartPosition = FormStartPosition.Manual;
                FormBorderStyle = FormBorderStyle.FixedDialog;
                MaximizeBox = false;
                MinimizeBox = false;

                Label headingLabel = new Label
                {
                    Text = "Please select which icons to update",
                    Dock = DockStyle.Top,
                    Height = 30,
                    TextAlign = ContentAlignment.MiddleLeft
                };

                keyOnlyRadio = new RadioButton
                {
                    Text = "Replace default 'Key' icons only",
                    AutoSize = true,
                    Checked = true,
                    Margin = new Padding(0, 2, 0, 2)
                };
                keyOnlyRadio.CheckedChanged += (_, __) => RefreshEntryList();

                anyBuiltInRadio = new RadioButton
                {
                    Text = "Replace any KeePass based icons",
                    AutoSize = true,
                    Margin = new Padding(0, 2, 0, 2)
                };
                anyBuiltInRadio.CheckedChanged += (_, __) => RefreshEntryList();

                Label warningLabel = new Label
                {
                    Text = "May replace intentionally selected built-in icons.",
                    AutoSize = true,
                    Margin = new Padding(18, 0, 0, 6)
                };

                FlowLayoutPanel optionsPanel = new FlowLayoutPanel
                {
                    Dock = DockStyle.Top,
                    Height = 70,
                    FlowDirection = FlowDirection.TopDown,
                    WrapContents = false,
                    AutoScroll = false,
                    Margin = new Padding(0)
                };
                optionsPanel.Controls.Add(keyOnlyRadio);
                optionsPanel.Controls.Add(anyBuiltInRadio);
                optionsPanel.Controls.Add(warningLabel);

                countLabel = new Label
                {
                    Dock = DockStyle.Top,
                    Height = 28,
                    Padding = new Padding(0, 6, 0, 6),
                    TextAlign = ContentAlignment.MiddleLeft
                };

                Label listCaptionLabel = new Label
                {
                    Text = "We will now search favicons for these entries:",
                    Dock = DockStyle.Top,
                    Height = 24,
                    TextAlign = ContentAlignment.MiddleLeft
                };

                entriesTextBox = new TextBox
                {
                    Multiline = true,
                    ReadOnly = true,
                    ScrollBars = ScrollBars.Vertical,
                    WordWrap = false,
                    Dock = DockStyle.Fill
                };

                Button okButton = new Button
                {
                    Text = "Start",
                    Width = 100
                };
                okButton.Click += (_, __) => OnStartClick();

                Button cancelButton = new Button
                {
                    Text = "Cancel",
                    DialogResult = DialogResult.Cancel,
                    Width = 100
                };

                FlowLayoutPanel buttonPanel = new FlowLayoutPanel
                {
                    Dock = DockStyle.Bottom,
                    FlowDirection = FlowDirection.RightToLeft,
                    Height = 40,
                    Padding = new Padding(8, 6, 8, 6)
                };

                buttonPanel.Controls.Add(cancelButton);
                buttonPanel.Controls.Add(okButton);

                Panel contentPanel = new Panel
                {
                    Dock = DockStyle.Fill,
                    Padding = new Padding(8, 8, 8, 0)
                };

                Panel separatorPanel = new Panel
                {
                    Dock = DockStyle.Bottom,
                    Height = 1,
                    BackColor = SystemColors.ControlDark
                };

                contentPanel.Controls.Add(entriesTextBox);
                contentPanel.Controls.Add(listCaptionLabel);
                contentPanel.Controls.Add(countLabel);
                contentPanel.Controls.Add(optionsPanel);
                contentPanel.Controls.Add(headingLabel);
                contentPanel.Controls.Add(separatorPanel);

                Controls.Add(contentPanel);
                Controls.Add(buttonPanel);

                AcceptButton = okButton;
                CancelButton = cancelButton;

                RefreshEntryList();
            }

            public void PositionNearOwner(Form owner)
            {
                if (owner == null)
                {
                    StartPosition = FormStartPosition.CenterScreen;
                    return;
                }

                int x = owner.Left + ((owner.Width - Width) / 2);
                int y = owner.Top + ((owner.Height - Height) / 2);

                if (x < 0) x = 0;
                if (y < 0) y = 0;

                Location = new Point(x, y);
            }

            private static string BuildEntriesText(IReadOnlyList<PwEntry> entries)
            {
                if (entries == null || entries.Count == 0)
                {
                    return "(No entries)";
                }

                StringBuilder sb = new StringBuilder();
                for (int i = 0; i < entries.Count; i++)
                {
                    PwEntry entry = entries[i];
                    if (entry == null)
                    {
                        continue;
                    }

                    string title = entry.Strings.ReadSafe(PwDefs.TitleField);
                    if (string.IsNullOrWhiteSpace(title))
                    {
                        title = "(untitled)";
                    }

                    string url = entry.Strings.ReadSafe(PwDefs.UrlField);
                    sb.Append(i + 1);
                    sb.Append(". ");
                    sb.Append(title);
                    sb.Append("  |  ");
                    sb.Append(url);
                    sb.AppendLine();
                }

                return sb.ToString();
            }

            private void OnStartClick()
            {
                ReplaceAnyKeePassBasedIcons = anyBuiltInRadio.Checked;
                DialogResult = DialogResult.OK;
                Close();
            }

            private IReadOnlyList<PwEntry> GetActiveEntries()
            {
                return anyBuiltInRadio.Checked ? anyBuiltInEntries : keyEntries;
            }

            private void RefreshEntryList()
            {
                IReadOnlyList<PwEntry> entries = GetActiveEntries();
                string modeText = anyBuiltInRadio.Checked ? "Replace any KeePass based icons" : "Replace default 'Key' icons only";
                countLabel.Text = string.Format("Mode: {0}  |  Entries: {1}", modeText, entries.Count);
                entriesTextBox.Text = BuildEntriesText(entries);
            }
        }

        private sealed class ExtractionStatusForm : ExtractorWindow
        {
            private const int MaxOutputCharacters = 5000;

            private readonly TextBox outputTextBox;
            private readonly RoundedPictureBox iconPreviewBox;
            private readonly Label iconSizeLabel;
            private readonly Button cancelButton;
            private readonly Button retryButton;
            private readonly Button closeButton;
            private readonly ContextMenuStrip outputContextMenu;
            private readonly System.Windows.Forms.Timer closeCountdownTimer;
            private Action cancelAction;
            private Action retryAction;
            private int countdownSeconds;
            private bool isInProgress;
            private bool isOutputContextMenuOpen;
            private bool pendingAutoClose;

            public ExtractionStatusForm()
            {
                Text = "Favicon Extractor";
                Width = 620;
                Height = 300;
                StartPosition = FormStartPosition.Manual;
                FormBorderStyle = FormBorderStyle.FixedDialog;
                MaximizeBox = false;
                MinimizeBox = false;

                outputTextBox = new TextBox();
                outputTextBox.Multiline = true;
                outputTextBox.ReadOnly = true;
                outputTextBox.ScrollBars = ScrollBars.Vertical;
                outputTextBox.WordWrap = true;
                outputTextBox.Dock = DockStyle.Fill;

                outputContextMenu = new ContextMenuStrip();
                ToolStripMenuItem copyMenuItem = new ToolStripMenuItem("Copy");
                copyMenuItem.Click += (_, __) =>
                {
                    if (!string.IsNullOrEmpty(outputTextBox.SelectedText))
                    {
                        Clipboard.SetText(outputTextBox.SelectedText);
                    }
                };

                ToolStripMenuItem selectAllMenuItem = new ToolStripMenuItem("Select All");
                selectAllMenuItem.Click += (_, __) => outputTextBox.SelectAll();

                outputContextMenu.Items.Add(copyMenuItem);
                outputContextMenu.Items.Add(selectAllMenuItem);
                outputContextMenu.Opening += (_, __) => isOutputContextMenuOpen = true;
                outputContextMenu.Closed += (_, __) =>
                {
                    isOutputContextMenuOpen = false;
                    TryCompletePendingAutoClose();
                };

                outputTextBox.ContextMenuStrip = outputContextMenu;

                iconPreviewBox = new RoundedPictureBox();
                iconPreviewBox.Width = 72;
                iconPreviewBox.Height = 72;
                iconPreviewBox.SizeMode = PictureBoxSizeMode.Zoom;
                iconPreviewBox.Margin = new Padding(0);

                iconSizeLabel = new Label();
                iconSizeLabel.Text = string.Empty;
                iconSizeLabel.TextAlign = ContentAlignment.MiddleCenter;
                iconSizeLabel.AutoSize = false;
                iconSizeLabel.Height = 20;
                iconSizeLabel.Dock = DockStyle.Fill;
                iconSizeLabel.Margin = new Padding(0);

                TableLayoutPanel contentPanel = new TableLayoutPanel();
                contentPanel.Dock = DockStyle.Fill;
                contentPanel.Padding = new Padding(8, 8, 8, 0);
                contentPanel.ColumnCount = 2;
                contentPanel.RowCount = 1;
                contentPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 80f));
                contentPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
                contentPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

                // Do not dock the preview so it can be centered within the left column
                iconPreviewBox.Dock = DockStyle.None;
                iconPreviewBox.Anchor = AnchorStyles.None;
                outputTextBox.Dock = DockStyle.Fill;

                TableLayoutPanel leftPanel = new TableLayoutPanel();
                leftPanel.RowCount = 3;
                leftPanel.ColumnCount = 1;
                leftPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
                leftPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 72f));
                leftPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 20f));
                leftPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
                leftPanel.Dock = DockStyle.Fill;
                leftPanel.Controls.Add(iconPreviewBox, 0, 0);
                leftPanel.Controls.Add(iconSizeLabel, 0, 1);
                iconPreviewBox.Anchor = AnchorStyles.None;
                iconSizeLabel.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

                contentPanel.Controls.Add(leftPanel, 0, 0);
                contentPanel.Controls.Add(outputTextBox, 1, 0);

                FlowLayoutPanel buttonPanel = new FlowLayoutPanel();
                buttonPanel.Dock = DockStyle.Bottom;
                buttonPanel.FlowDirection = FlowDirection.RightToLeft;
                buttonPanel.Height = 40;
                buttonPanel.Padding = new Padding(8, 6, 8, 6);

                closeButton = new Button();
                closeButton.Text = "OK";
                closeButton.Width = 100;
                closeButton.Enabled = false;
                closeButton.Click += (_, __) => Close();

                cancelButton = new Button();
                cancelButton.Text = "Cancel";
                cancelButton.Width = 100;
                cancelButton.Click += OnCancelClick;

                retryButton = new Button();
                retryButton.Text = "Retry";
                retryButton.Width = 100;
                retryButton.Visible = false;
                retryButton.Enabled = false;
                retryButton.Click += OnRetryClick;

                buttonPanel.Controls.Add(closeButton);
                buttonPanel.Controls.Add(retryButton);
                buttonPanel.Controls.Add(cancelButton);

                closeCountdownTimer = new System.Windows.Forms.Timer();
                closeCountdownTimer.Interval = 1000;
                closeCountdownTimer.Tick += OnCloseCountdownTick;
                isInProgress = true;

                Controls.Add(contentPanel);
                Controls.Add(buttonPanel);

                WireAutoCloseCancellationOnClick(this);
            }

            public void SetAssignedIconPreview(byte[] pngBytes)
            {
                if (pngBytes == null || pngBytes.Length == 0 || IsDisposed)
                {
                    return;
                }

                if (InvokeRequired)
                {
                    BeginInvoke(new Action<byte[]>(SetAssignedIconPreview), pngBytes);
                    return;
                }

                Image previous = iconPreviewBox.Image;
                Size? newSize = null;
                using (MemoryStream ms = new MemoryStream(pngBytes))
                using (Image source = Image.FromStream(ms))
                {
                    iconPreviewBox.Image = new Bitmap(source);
                    newSize = source?.Size;
                }

                if (previous != null)
                {
                    previous.Dispose();
                }

                // Update size label
                if (newSize.HasValue)
                {
                    iconSizeLabel.Text = newSize.Value.Width + " x " + newSize.Value.Height;
                }
                else
                {
                    iconSizeLabel.Text = string.Empty;
                }
            }

            public void AttachCancelAction(Action action)
            {
                cancelAction = action;
            }

            public void AttachRetryAction(Action action)
            {
                retryAction = action;
            }

            public void BeginProgress()
            {
                if (IsDisposed)
                {
                    return;
                }

                if (InvokeRequired)
                {
                    BeginInvoke(new Action(BeginProgress));
                    return;
                }

                closeCountdownTimer.Stop();
                outputTextBox.Clear();
                ClearPreviewImage();
                pendingAutoClose = false;
                isOutputContextMenuOpen = false;
                cancelButton.Enabled = true;
                closeButton.Text = "OK";
                closeButton.Enabled = false;
                retryButton.Visible = false;
                retryButton.Enabled = false;
                isInProgress = true;
            }

            public void PositionNearOwner(Form owner)
            {
                if (owner == null)
                {
                    StartPosition = FormStartPosition.CenterScreen;
                    return;
                }

                int x = owner.Left + ((owner.Width - Width) / 2);
                int y = owner.Top + ((owner.Height - Height) / 2);

                if (x < 0) x = 0;
                if (y < 0) y = 0;

                Location = new System.Drawing.Point(x, y);
            }

            public void AppendLineSafe(string line)
            {
                if (IsDisposed)
                {
                    return;
                }

                if (InvokeRequired)
                {
                    BeginInvoke(new Action<string>(AppendLineSafe), line);
                    return;
                }

                outputTextBox.AppendText(line + Environment.NewLine);
                TrimOutputIfNeeded();
            }

            private void TrimOutputIfNeeded()
            {
                string text = outputTextBox.Text;
                if (string.IsNullOrEmpty(text) || text.Length <= MaxOutputCharacters)
                {
                    return;
                }

                outputTextBox.Text = text.Substring(text.Length - MaxOutputCharacters, MaxOutputCharacters);
                outputTextBox.SelectionStart = outputTextBox.TextLength;
                outputTextBox.ScrollToCaret();
            }

            public void MarkCompletedWithCountdown(int seconds)
            {
                if (seconds < 0) seconds = 0;

                if (IsDisposed)
                {
                    return;
                }

                if (InvokeRequired)
                {
                    BeginInvoke(new Action<int>(MarkCompletedWithCountdown), seconds);
                    return;
                }

                cancelButton.Enabled = false;
                closeButton.Enabled = true;
                isInProgress = false;

                countdownSeconds = seconds;
                UpdateCloseButtonCountdownText();

                if (countdownSeconds == 0)
                {
                    Close();
                    return;
                }

                closeCountdownTimer.Start();
            }

            public void MarkCompleted()
            {
                SetTerminalWithoutAutoClose(false);
            }

            public void MarkFailed()
            {
                SetTerminalWithoutAutoClose(true);
            }

            public void MarkCanceled()
            {
                SetTerminalWithoutAutoClose(false);
            }

            private void SetTerminalWithoutAutoClose(bool showRetry)
            {
                if (IsDisposed)
                {
                    return;
                }

                if (InvokeRequired)
                {
                    BeginInvoke(new Action<bool>(SetTerminalWithoutAutoClose), showRetry);
                    return;
                }

                closeCountdownTimer.Stop();
                cancelButton.Enabled = false;
                closeButton.Text = "OK";
                closeButton.Enabled = true;
                retryButton.Visible = showRetry;
                retryButton.Enabled = showRetry;
                isInProgress = false;
            }

            private void OnCancelClick(object sender, EventArgs e)
            {
                cancelButton.Enabled = false;
                AppendLineSafe("Cancel requested...");
                Action action = cancelAction;
                if (action != null)
                {
                    action();
                }
            }

            private void OnRetryClick(object sender, EventArgs e)
            {
                retryButton.Enabled = false;
                Action action = retryAction;
                if (action != null)
                {
                    action();
                }
            }

            private void OnCloseCountdownTick(object sender, EventArgs e)
            {
                countdownSeconds--;
                if (countdownSeconds <= 0)
                {
                    closeCountdownTimer.Stop();
                    if (isOutputContextMenuOpen)
                    {
                        pendingAutoClose = true;
                        closeButton.Text = "OK";
                        return;
                    }

                    Close();
                    return;
                }

                UpdateCloseButtonCountdownText();
            }

            private void OnAnyControlMouseDown(object sender, MouseEventArgs e)
            {
                CancelAutoCloseCountdown();
            }

            private void CancelAutoCloseCountdown()
            {
                if (IsDisposed)
                {
                    return;
                }

                if (InvokeRequired)
                {
                    BeginInvoke(new Action(CancelAutoCloseCountdown));
                    return;
                }

                if (!closeCountdownTimer.Enabled && !pendingAutoClose && countdownSeconds <= 0)
                {
                    return;
                }

                closeCountdownTimer.Stop();
                pendingAutoClose = false;
                countdownSeconds = 0;
                UpdateCloseButtonCountdownText();
            }

            private void UpdateCloseButtonCountdownText()
            {
                closeButton.Text = countdownSeconds > 0
                    ? "OK (" + countdownSeconds + ")"
                    : "OK";
            }

            private void TryCompletePendingAutoClose()
            {
                if (!pendingAutoClose || IsDisposed)
                {
                    return;
                }

                if (InvokeRequired)
                {
                    BeginInvoke(new Action(TryCompletePendingAutoClose));
                    return;
                }

                if (isOutputContextMenuOpen)
                {
                    return;
                }

                pendingAutoClose = false;
                Close();
            }

            private void WireAutoCloseCancellationOnClick(Control root)
            {
                if (root == null)
                {
                    return;
                }

                root.MouseDown += OnAnyControlMouseDown;
                foreach (Control child in root.Controls)
                {
                    WireAutoCloseCancellationOnClick(child);
                }
            }

            protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
            {
                if (keyData == Keys.Escape)
                {
                    if (cancelButton.Enabled)
                    {
                        OnCancelClick(this, EventArgs.Empty);
                    }
                    else if (closeButton.Enabled)
                    {
                        Close();
                    }

                    return true;
                }

                return base.ProcessCmdKey(ref msg, keyData);
            }

            protected override void OnFormClosing(FormClosingEventArgs e)
            {
                if (e.CloseReason == CloseReason.UserClosing && isInProgress)
                {
                    if (cancelButton.Enabled)
                    {
                        OnCancelClick(this, EventArgs.Empty);
                    }

                    // KeePass sets Cancel before closing registered windows on lock.
                    // Ordinary user closes still wait for the running task to finish.
                    if (DialogResult != DialogResult.Cancel)
                    {
                        e.Cancel = true;
                        return;
                    }
                }

                base.OnFormClosing(e);
            }

            protected override void OnFormClosed(FormClosedEventArgs e)
            {
                closeCountdownTimer.Stop();
                ClearPreviewImage();

                base.OnFormClosed(e);
            }

            private void ClearPreviewImage()
            {
                Image image = iconPreviewBox.Image;
                if (image != null)
                {
                    iconPreviewBox.Image = null;
                    image.Dispose();
                }

                // Clear size label as well
                try
                {
                    if (iconSizeLabel != null)
                    {
                        iconSizeLabel.Text = string.Empty;
                    }
                }
                catch
                {
                    // ignore UI clear errors
                }
            }
        }

        private sealed class RoundedPictureBox : PictureBox
        {
            private const int CornerRadius = 8;

            protected override void OnPaint(PaintEventArgs pe)
            {
                Graphics graphics = pe.Graphics;
                graphics.SmoothingMode = SmoothingMode.AntiAlias;

                using (GraphicsPath path = CreateRoundedRectPath(ClientRectangle, CornerRadius))
                {
                    Region = new Region(path);

                    using (SolidBrush backBrush = new SolidBrush(BackColor))
                    {
                        graphics.FillPath(backBrush, path);
                    }

                    if (Image != null)
                    {
                        Region previousClip = graphics.Clip;
                        graphics.SetClip(path);
                        graphics.DrawImage(Image, ClientRectangle);
                        graphics.Clip = previousClip;
                    }

                    using (Pen borderPen = new Pen(Color.FromArgb(110, ForeColor), 1f))
                    {
                        graphics.DrawPath(borderPen, path);
                    }
                }
            }

            private static GraphicsPath CreateRoundedRectPath(Rectangle rect, int radius)
            {
                int diameter = Math.Max(1, radius * 2);
                Rectangle arc = new Rectangle(rect.X, rect.Y, diameter, diameter);
                GraphicsPath path = new GraphicsPath();

                path.AddArc(arc, 180, 90);
                arc.X = rect.Right - diameter;
                path.AddArc(arc, 270, 90);
                arc.Y = rect.Bottom - diameter;
                path.AddArc(arc, 0, 90);
                arc.X = rect.X;
                path.AddArc(arc, 90, 90);
                path.CloseFigure();

                return path;
            }
        }

        private sealed class DiagnosticsProgressForm : ExtractorWindow
        {
            private readonly TextBox outputTextBox;
            private readonly Button closeButton;

            public DiagnosticsProgressForm()
            {
                Text = "FaviconExtractor Diagnostics";
                Width = 760;
                Height = 480;
                StartPosition = FormStartPosition.Manual;

                outputTextBox = new TextBox();
                outputTextBox.Multiline = true;
                outputTextBox.ReadOnly = true;
                outputTextBox.ScrollBars = ScrollBars.Vertical;
                outputTextBox.WordWrap = false;
                outputTextBox.Dock = DockStyle.Fill;

                closeButton = new Button();
                closeButton.Text = "Close";
                closeButton.Dock = DockStyle.Bottom;
                closeButton.Height = 34;
                closeButton.Enabled = false;
                closeButton.Click += (_, __) => Close();

                Controls.Add(outputTextBox);
                Controls.Add(closeButton);
            }

            public void PositionNearOwner(Form owner)
            {
                if (owner == null)
                {
                    StartPosition = FormStartPosition.CenterScreen;
                    return;
                }

                int x = owner.Left + ((owner.Width - Width) / 2);
                int y = owner.Top + ((owner.Height - Height) / 2);

                if (x < 0) x = 0;
                if (y < 0) y = 0;

                Location = new System.Drawing.Point(x, y);
            }

            public void AppendLineSafe(string line)
            {
                if (IsDisposed)
                {
                    return;
                }

                if (InvokeRequired)
                {
                    BeginInvoke(new Action<string>(AppendLineSafe), line);
                    return;
                }

                outputTextBox.AppendText(line + Environment.NewLine);
            }

            public void MarkCompleted()
            {
                AppendLineSafe(string.Empty);
                AppendLineSafe("Diagnostics completed.");
                EnableClosing();
            }

            public void MarkFailed(string message)
            {
                AppendLineSafe(string.Empty);
                AppendLineSafe("Diagnostics failed: " + message);
                EnableClosing();
            }

            private void EnableClosing()
            {
                if (IsDisposed)
                {
                    return;
                }

                if (InvokeRequired)
                {
                    BeginInvoke(new Action(EnableClosing));
                    return;
                }

                closeButton.Enabled = true;
            }
        }
    }
}
