using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace bpmGenie;

public partial class frmMain : Form
{
    private CancellationTokenSource? _cancellationTokenSource;
    private CancellationTokenSource? _applyCancellation;

    // Set when the window is closed during a scan or Apply; it closes once the current file is done
    private bool _closeWhenIdle;

    // Selected key detection algorithms and quorum/ensemble settings
    private List<KeyAnalyzerKind> _selectedKeyKinds;
    private KeyCombinationMode _keyCombinationMode = KeyCombinationMode.WeightedProbability;
    private int _keyMinQuorum = 2;
    private bool _keyFullSong = true;

    private sealed record AnalyzerChoice(string Label, BpmAnalyzerKind Kind)
    {
        public override string ToString() => Label;
    }

    private sealed record KeyFormatChoice(string Label, KeyNotation? Notation)
    {
        public override string ToString() => Label;
    }

    public frmMain()
    {
        InitializeComponent();
        FormClosing += frmMain_FormClosing;

        // Populate available BPM analyzers; prefer Beat This! when the ONNX model is present
        bool hasBeatThisModel = File.Exists(BeatThisAnalyzer.FindDefaultModelPath());
        cmbAnalyzer.Items.Add(new AnalyzerChoice("Beat This! (AI)", BpmAnalyzerKind.BeatThis));
        cmbAnalyzer.Items.Add(new AnalyzerChoice("Beat This! DBN (AI)", BpmAnalyzerKind.BeatThisDbn));
        cmbAnalyzer.Items.Add(new AnalyzerChoice("BpmGenie V2 (DSP)", BpmAnalyzerKind.V2));
        cmbAnalyzer.Items.Add(new AnalyzerChoice("BpmGenie V1 (Legacy)", BpmAnalyzerKind.V1));
        cmbAnalyzer.SelectedIndex = hasBeatThisModel ? 0 : 2;

        // Default key algorithms: winning KeyNet+TTA + OpenKeyScan3+TTA ensemble when available
        _selectedKeyKinds = BuildDefaultKeyKinds();
        _keyMinQuorum = _selectedKeyKinds.Count <= 1 ? 1 : (_selectedKeyKinds.Count / 2) + 1;

        // Populate key detection format options
        cmbKeyFormat.Items.Add(new KeyFormatChoice("Key: Standard (Am)", KeyNotation.Standard));
        cmbKeyFormat.Items.Add(new KeyFormatChoice("Key: Camelot (8A)", KeyNotation.Camelot));
        cmbKeyFormat.Items.Add(new KeyFormatChoice("Key: Open Key (1m)", KeyNotation.OpenKey));
        cmbKeyFormat.Items.Add(new KeyFormatChoice("Key: Off", null));
        cmbKeyFormat.SelectedIndex = 0;

        UpdateKeyModelsButton();

        // New ID3v2 tags are 2.3; an existing 2.3 or 2.4 tag keeps its version when saved
        TagLib.Id3v2.Tag.DefaultVersion = 3;
        TagLib.Id3v2.Tag.ForceDefaultVersion = false;
    }

    private static List<KeyAnalyzerKind> BuildDefaultKeyKinds()
    {
        var defaults = new List<KeyAnalyzerKind>();
        if (KeyAnalyzerFactory.IsAvailable(KeyAnalyzerKind.KeyNetTta))
            defaults.Add(KeyAnalyzerKind.KeyNetTta);
        if (KeyAnalyzerFactory.IsAvailable(KeyAnalyzerKind.OpenKeyScan3Tta))
            defaults.Add(KeyAnalyzerKind.OpenKeyScan3Tta);
        if (defaults.Count == 0)
            defaults.Add(KeyAnalyzerKind.ChromaDsp);
        return defaults;
    }

    private KeyNotation? SelectedKeyNotation =>
        (cmbKeyFormat.SelectedItem as KeyFormatChoice)?.Notation;

    private void UpdateKeyModelsButton()
    {
        bool keyEnabled = SelectedKeyNotation.HasValue;
        btnKeyModels.Enabled = keyEnabled && _cancellationTokenSource == null && _applyCancellation == null;

        if (_selectedKeyKinds.Count == 1)
        {
            btnKeyModels.Text = $"Key: {_selectedKeyKinds[0]}...";
        }
        else
        {
            string modeTag = _keyCombinationMode switch
            {
                KeyCombinationMode.StrictQuorum => $"Quorum {_keyMinQuorum}/{_selectedKeyKinds.Count}",
                KeyCombinationMode.QuorumWithFallback => $"Q-FB {_keyMinQuorum}/{_selectedKeyKinds.Count}",
                _ => $"Ensemble ({_selectedKeyKinds.Count})"
            };
            btnKeyModels.Text = $"{modeTag}...";
        }
    }

    private void btnKeyModels_Click(object? sender, EventArgs e)
    {
        using var dlg = new frmKeyAlgorithms(_selectedKeyKinds, _keyCombinationMode, _keyMinQuorum, _keyFullSong);
        if (dlg.ShowDialog(this) != DialogResult.OK)
            return;

        _selectedKeyKinds = dlg.SelectedKinds;
        _keyCombinationMode = dlg.CombinationMode;
        _keyMinQuorum = dlg.MinQuorum;
        _keyFullSong = dlg.FullSongForKey;
        UpdateKeyModelsButton();

        // Re-evaluate quorum/ensemble live on already-scanned rows using preserved per-algorithm votes
        ReevaluateGridKeys();
    }

    private void cmbKeyFormat_SelectedIndexChanged(object? sender, EventArgs e)
    {
        UpdateKeyModelsButton();
        RefreshGridKeyDisplay();
    }

    private void ReevaluateGridKeys()
    {
        KeyNotation? notation = SelectedKeyNotation;
        foreach (DataGridViewRow row in gridFiles.Rows)
        {
            if (row.Tag is KeyAnalysisResult existing && existing.Votes.Count >= 2)
            {
                double[] weights = existing.Votes.Select(v => GetWeightForAnalyzerName(v.AnalyzerName)).ToArray();
                KeyAnalysisResult recomputed = EnsembleKeyAnalyzer.Combine(
                    existing.Votes, weights, _keyCombinationMode, _keyMinQuorum);
                row.Tag = recomputed;
                ApplyKeyResultToRow(row, recomputed, notation);
            }
            else if (row.Tag is KeyAnalysisResult single)
            {
                ApplyKeyResultToRow(row, single, notation);
            }
        }
    }

    private void RefreshGridKeyDisplay()
    {
        KeyNotation? notation = SelectedKeyNotation;
        foreach (DataGridViewRow row in gridFiles.Rows)
        {
            if (row.Tag is KeyAnalysisResult keyResult)
            {
                ApplyKeyResultToRow(row, keyResult, notation);
            }
        }
    }

    private static double GetWeightForAnalyzerName(string name)
    {
        if (name.StartsWith("OpenKeyScan3", StringComparison.OrdinalIgnoreCase)) return 0.65;
        if (name.StartsWith("KeyNet", StringComparison.OrdinalIgnoreCase)) return 0.35;
        if (name.StartsWith("Chroma", StringComparison.OrdinalIgnoreCase)) return 0.15;
        return 1.0;
    }

    private void ApplyKeyResultToRow(DataGridViewRow row, KeyAnalysisResult keyResult, KeyNotation? notation)
    {
        if (!notation.HasValue)
        {
            row.Cells[colKey.Index].Value = "";
            row.Cells[colKeyVotes.Index].Value = "";
            row.Cells[colKey.Index].ToolTipText = "";
            row.Cells[colKeyVotes.Index].ToolTipText = "";
            return;
        }

        string formatted = keyResult.HasKey ? keyResult.Format(notation.Value) : "";
        row.Cells[colKey.Index].Value = formatted;

        string votesText = "";
        if (keyResult.TotalVotes >= 2)
        {
            votesText = keyResult.HasQuorum
                ? $"{keyResult.AgreementCount}/{keyResult.TotalVotes}"
                : $"{keyResult.AgreementCount}/{keyResult.TotalVotes}!";
        }
        else if (keyResult.HasKey)
        {
            votesText = $"{keyResult.Confidence:P0}";
        }
        row.Cells[colKeyVotes.Index].Value = votesText;

        string tooltip = BuildKeyTooltip(keyResult, notation.Value);
        row.Cells[colKey.Index].ToolTipText = tooltip;
        row.Cells[colKeyVotes.Index].ToolTipText = tooltip;
    }

    private static string BuildKeyTooltip(KeyAnalysisResult keyResult, KeyNotation notation)
    {
        var sb = new StringBuilder();
        if (keyResult.HasKey)
        {
            sb.Append($"{keyResult.DisplayName} ({keyResult.Camelot} / {keyResult.OpenKey}) — {keyResult.Confidence:P0}");
            if (keyResult.TotalVotes >= 2)
                sb.Append(keyResult.HasQuorum ? $"  [Quorum {keyResult.AgreementCount}/{keyResult.TotalVotes}]" : $"  [No quorum {keyResult.AgreementCount}/{keyResult.TotalVotes}]");
        }
        else
        {
            sb.Append(keyResult.TotalVotes >= 2 && !keyResult.HasQuorum
                ? $"No quorum ({keyResult.AgreementCount}/{keyResult.TotalVotes} max agreement)"
                : "No musical key detected");
        }

        if (keyResult.Votes.Count > 0)
        {
            foreach (KeyVote vote in keyResult.Votes)
            {
                sb.AppendLine();
                if (vote.Result.HasKey)
                {
                    string keyText = vote.Result.Format(notation);
                    string alt = notation == KeyNotation.Camelot ? "" : $" ({vote.Result.Camelot})";
                    sb.Append($"  • {keyText}{alt} — {vote.Result.Confidence:P0} — {vote.AnalyzerName}");
                }
                else
                {
                    sb.Append($"  • none — {vote.AnalyzerName}");
                }
            }
        }
        return sb.ToString();
    }

    private void frmMain_FormClosing(object? sender, FormClosingEventArgs e)
    {
        // Let a tag save finish rather than end the process in the middle of writing a file,
        // and let a scan stop its ffmpeg process
        if (_applyCancellation != null || _cancellationTokenSource != null)
        {
            e.Cancel = true;
            _closeWhenIdle = true;
            _applyCancellation?.Cancel();
            _cancellationTokenSource?.Cancel();
            lblStatus.Text = "Finishing the current file before closing...";
        }
    }

    private async void btnSelectFolder_Click(object sender, EventArgs e)
    {
        if (_cancellationTokenSource != null)
        {
            // If already running, cancel it
            _cancellationTokenSource.Cancel();
            btnSelectFolder.Text = "Select Folder";
            btnSelectFolder.BackColor = Color.FromArgb(0, 120, 215);
            return;
        }

        using var fbd = new FolderBrowserDialog
        {
            Description = "Select a folder containing MP3 files to scan",
            UseDescriptionForTitle = true
        };

        if (fbd.ShowDialog() == DialogResult.OK)
        {
            await StartScanningAsync(fbd.SelectedPath);
        }
    }

    private async Task StartScanningAsync(string folderPath)
    {
        lblTitle.Text = folderPath;
        gridFiles.Rows.Clear();
        lblStatus.Text = "Finding MP3 files...";
        progressBar.Value = 0;
        btnApply.Enabled = false;

        // Not clickable while the folder is read; it only becomes Stop Scanning once the scan starts
        btnSelectFolder.Enabled = false;
        cmbAnalyzer.Enabled = false;
        cmbKeyFormat.Enabled = false;
        btnKeyModels.Enabled = false;

        var splash = new frmSplash();
        splash.Show(this);
        splash.Refresh(); // Force immediate paint to avoid white-box freezing

        List<(string file, string artist, string title, uint tagBpm, string tagKey)> fileDataList;
        try
        {
            // Push heavy file IO and TagLib reading to background thread
            fileDataList = await Task.Run(() => FindMp3Files(folderPath));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException)
        {
            lblStatus.Text = "Could not read the folder: " + ex.Message;
            cmbAnalyzer.Enabled = true;
            cmbKeyFormat.Enabled = true;
            UpdateKeyModelsButton();
            return;
        }
        finally
        {
            splash.Close();
            btnSelectFolder.Enabled = true;
        }

        if (fileDataList.Count == 0)
        {
            lblStatus.Text = "No MP3 files found in the directory.";
            cmbAnalyzer.Enabled = true;
            cmbKeyFormat.Enabled = true;
            UpdateKeyModelsButton();
            return;
        }

        var selectedChoice = cmbAnalyzer.SelectedItem as AnalyzerChoice
            ?? new AnalyzerChoice("BpmGenie V2 (DSP)", BpmAnalyzerKind.V2);
        KeyNotation? keyNotation = SelectedKeyNotation;
        List<KeyAnalyzerKind> activeKeyKinds = _selectedKeyKinds.ToList();
        KeyCombinationMode activeKeyMode = _keyCombinationMode;
        int activeMinQuorum = _keyMinQuorum;
        bool activeKeyFullSong = _keyFullSong;

        IBpmAnalyzer analyzer;
        IKeyAnalyzer? keyAnalyzer = null;
        try
        {
            lblStatus.Text = keyNotation.HasValue
                ? $"Loading {selectedChoice.Label} + {activeKeyKinds.Count} key model(s)..."
                : $"Loading {selectedChoice.Label}...";

            analyzer = await Task.Run(() => BpmAnalyzerFactory.Create(selectedChoice.Kind));
            if (keyNotation.HasValue)
            {
                keyAnalyzer = await Task.Run(() => KeyAnalyzerFactory.CreateCombined(
                    activeKeyKinds, activeKeyMode, activeMinQuorum));
            }
        }
        catch (Exception ex)
        {
            keyAnalyzer?.Dispose();
            lblStatus.Text = $"Failed to initialize analyzer: {ex.Message}";
            cmbAnalyzer.Enabled = true;
            cmbKeyFormat.Enabled = true;
            UpdateKeyModelsButton();
            return;
        }

        progressBar.Maximum = fileDataList.Count;
        btnSelectFolder.Text = "Stop Scanning";
        btnSelectFolder.BackColor = Color.FromArgb(200, 50, 50);

        // Keep each file's row object: sorting the grid reorders rows, so an index would
        // point at another file's row by the time its result arrives
        var rows = new List<DataGridViewRow>(fileDataList.Count);
        gridFiles.SuspendLayout();
        foreach (var data in fileDataList)
        {
            int rowIndex = gridFiles.Rows.Add(
                Path.GetFileName(data.file),
                data.title,
                data.artist,
                "Pending...",
                "",
                "",
                data.tagKey,
                "",
                data.tagBpm > 0 ? data.tagBpm.ToString() : "",
                data.file);
            rows.Add(gridFiles.Rows[rowIndex]);
        }
        gridFiles.ResumeLayout();

        string engineSummary = keyAnalyzer != null ? $"{keyAnalyzer.Name} + {analyzer.Name}" : analyzer.Name;
        lblStatus.Text = $"Scanning {fileDataList.Count} files with {engineSummary}...";

        _cancellationTokenSource = new CancellationTokenSource();
        int completedCount = 0;

        try
        {
            // Process files sequentially (safer for UI and simpler ffmpeg concurrency)
            for (int i = 0; i < fileDataList.Count; i++)
            {
                _cancellationTokenSource.Token.ThrowIfCancellationRequested();

                var file = fileDataList[i].file;
                var row = rows[i];

                row.Cells[colStatus.Index].Value = "Scanning...";

                // Scrolling throws when the grid is too short to show any row
                if (gridFiles.DisplayedRowCount(true) > 0)
                    gridFiles.FirstDisplayedScrollingRowIndex = Math.Max(0, row.Index - 5);

                try
                {
                    var (bpmResult, keyResult) = await BpmAnalyzer.DetectBpmAndKeyAsync(
                        analyzer, keyAnalyzer, file, _cancellationTokenSource.Token, 0, 60, activeKeyFullSong);

                    // 0 means silent or no beat; Apply saves it as no BPM
                    row.Cells[colStatus.Index].Value = "Completed";
                    row.Cells[colBpm.Index].Value = bpmResult.RoundedBpm.ToString();

                    if (keyNotation.HasValue)
                    {
                        row.Tag = keyResult;
                        ApplyKeyResultToRow(row, keyResult, SelectedKeyNotation);
                    }
                }
                catch (OperationCanceledException)
                {
                    row.Cells[colStatus.Index].Value = "Canceled";
                    throw;
                }
                catch (Exception ex)
                {
                    row.Cells[colStatus.Index].Value = "Error";
                    row.Cells[colBpm.Index].ToolTipText = ex.Message;
                }

                completedCount++;
                progressBar.Value = completedCount;
                lblStatus.Text = $"Scanned {completedCount} of {fileDataList.Count} files ({engineSummary})...";
            }

            lblStatus.Text = $"Scan Complete ({engineSummary}).";
            btnApply.Enabled = true;
        }
        catch (OperationCanceledException)
        {
            lblStatus.Text = "Scan Canceled by user.";
            btnApply.Enabled = true; // allow saving whatever was completed
        }
        finally
        {
            keyAnalyzer?.Dispose();
            analyzer.Dispose();
            _cancellationTokenSource?.Dispose();
            _cancellationTokenSource = null;
            btnSelectFolder.Text = "Select Folder";
            btnSelectFolder.BackColor = Color.FromArgb(0, 120, 215);
            cmbAnalyzer.Enabled = true;
            cmbKeyFormat.Enabled = true;
            UpdateKeyModelsButton();

            if (_closeWhenIdle) Close();
        }
    }

    /// <summary>
    /// Every MP3 under <paramref name="folderPath"/> with its artist, title,
    /// BPM tag (0 if none), and initial key tag (<c>TKEY</c>, empty if none).
    /// Folders that can't be opened, and system folders such as the Recycle Bin
    /// and System Volume Information, are skipped.
    /// </summary>
    private static List<(string file, string artist, string title, uint tagBpm, string tagKey)> FindMp3Files(string folderPath)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.System
        };
        var mp3Files = Directory.EnumerateFiles(folderPath, "*.mp3", options).ToList();
        var results = new List<(string file, string artist, string title, uint tagBpm, string tagKey)>();

        foreach (var file in mp3Files)
        {
            string artist = "";
            string title = "";
            uint tagBpm = 0;
            string tagKey = "";
            try
            {
                using var tFile = TagLib.File.Create(file);
                if (tFile.Tag != null)
                {
                    artist = tFile.Tag.FirstPerformer ?? "";
                    title = tFile.Tag.Title ?? "";
                }

                // BPM (TBPM) and Initial Key (TKEY) from the ID3v2 tag (any version), the tag Apply writes
                if (tFile.GetTag(TagLib.TagTypes.Id3v2) is TagLib.Id3v2.Tag id3v2)
                {
                    tagBpm = id3v2.BeatsPerMinute;
                    tagKey = (id3v2.InitialKey ?? "").Trim();
                }
            }
            catch { /* Ignore unreadable tags */ }

            results.Add((file, artist, title, tagBpm, tagKey));
        }
        return results;
    }

    private async void btnApply_Click(object sender, EventArgs e)
    {
        if (_applyCancellation != null)
        {
            // Saving: stop after the current file
            _applyCancellation.Cancel();
            return;
        }

        bool writeKeys = SelectedKeyNotation.HasValue;

        // Only attempt to save if we have a completed computation whose BPM or Key differs from the tag
        var pending = new List<(DataGridViewRow row, uint bpm, bool saveKey, string? key, string filePath)>();
        int unchangedCount = 0;
        foreach (DataGridViewRow row in gridFiles.Rows)
        {
            string status = row.Cells[colStatus.Index].Value?.ToString() ?? "";
            string bpmStr = row.Cells[colBpm.Index].Value?.ToString() ?? "";
            string tagStr = row.Cells[colTag.Index].Value?.ToString() ?? "";
            string keyStr = (row.Cells[colKey.Index].Value?.ToString() ?? "").Trim();
            string keyTagStr = (row.Cells[colKeyTag.Index].Value?.ToString() ?? "").Trim();
            string filePath = row.Cells[colPath.Index].Value?.ToString() ?? "";

            if (status == "Completed" && uint.TryParse(bpmStr, out uint bpmVal) && !string.IsNullOrEmpty(filePath))
            {
                // A blank Tag is no BPM, the same as 0
                uint tagVal = uint.TryParse(tagStr, out uint parsed) ? parsed : 0;
                bool bpmChanged = tagVal != bpmVal;

                // Only write key if key detection ran AND produced a valid key (in Strict Quorum,
                // tracks without quorum leave TKEY untouched rather than erasing existing tags)
                bool hasWritableKey = writeKeys
                    && row.Tag is KeyAnalysisResult kr
                    && kr.HasKey;
                bool keyChanged = hasWritableKey && !string.Equals(keyStr, keyTagStr, StringComparison.Ordinal);

                if (!bpmChanged && !keyChanged)
                {
                    // The file already has these BPM and Key tags; skip rewriting it
                    row.Cells[colStatus.Index].Value = "Unchanged";
                    unchangedCount++;
                }
                else
                {
                    pending.Add((row, bpmVal, hasWritableKey, keyStr, filePath));
                }
            }
        }

        int savedCount = 0;
        int errorCount = 0;

        _applyCancellation = new CancellationTokenSource();
        var token = _applyCancellation.Token;
        btnApply.Text = "Stop Saving";
        btnSelectFolder.Enabled = false;
        cmbAnalyzer.Enabled = false;
        cmbKeyFormat.Enabled = false;
        btnKeyModels.Enabled = false;
        progressBar.Value = 0;
        progressBar.Maximum = Math.Max(1, pending.Count);

        try
        {
            foreach (var (row, bpmVal, saveKey, keyVal, filePath) in pending)
            {
                if (token.IsCancellationRequested) break;

                row.Cells[colStatus.Index].Value = "Saving...";

                // Save off the UI thread so the window stays responsive
                string? error = await Task.Run(() => SaveTags(filePath, bpmVal, saveKey, keyVal));
                if (error == null)
                {
                    row.Cells[colStatus.Index].Value = "Saved!";
                    row.Cells[colTag.Index].Value = bpmVal > 0 ? bpmVal.ToString() : "";
                    if (saveKey)
                        row.Cells[colKeyTag.Index].Value = keyVal ?? "";
                    savedCount++;
                }
                else
                {
                    row.Cells[colStatus.Index].Value = "Save Error";
                    row.Cells[colBpm.Index].ToolTipText = error;
                    errorCount++;
                }

                progressBar.Value = savedCount + errorCount;
                lblStatus.Text = $"Saving {savedCount + errorCount} of {pending.Count} files...";
            }
        }
        finally
        {
            bool stopped = token.IsCancellationRequested;
            _applyCancellation.Dispose();
            _applyCancellation = null;
            btnApply.Text = "Apply";
            btnSelectFolder.Enabled = true;
            cmbAnalyzer.Enabled = true;
            cmbKeyFormat.Enabled = true;
            UpdateKeyModelsButton();
            lblStatus.Text = $"Apply operation {(stopped ? "stopped" : "complete")}. Saved: {savedCount}, Unchanged: {unchangedCount}, Errors: {errorCount}";

            if (_closeWhenIdle) Close();
        }
    }

    /// <summary>
    /// Writes <paramref name="bpm"/> (<c>TBPM</c>) and optionally <paramref name="key"/> (<c>TKEY</c>)
    /// to the file's ID3v2 tag, keeping its version (2.3 or 2.4), or to a new ID3v2.3 tag if the file
    /// has none. A BPM of 0 removes <c>TBPM</c>; an empty key removes <c>TKEY</c> when <paramref name="saveKey"/>
    /// is true. Other tags are left untouched. Returns null on success, or the error message.
    /// </summary>
    private static string? SaveTags(string filePath, uint bpm, bool saveKey, string? key)
    {
        try
        {
            using var file = TagLib.File.Create(filePath);
            var tagsOnDisk = file.TagTypesOnDisk;

            bool writingKey = saveKey && !string.IsNullOrWhiteSpace(key);
            // Nothing to write and no existing ID3v2 tag to clear
            if (bpm == 0 && !writingKey && !tagsOnDisk.HasFlag(TagLib.TagTypes.Id3v2))
                return null;

            if (file.GetTag(TagLib.TagTypes.Id3v2, true) is not TagLib.Id3v2.Tag id3v2)
                return "This file can't hold an ID3v2 tag";

            // TagLib removes the BPM (TBPM) frame for 0
            id3v2.BeatsPerMinute = bpm;

            // TagLib writes TKEY for non-empty InitialKey and removes TKEY for null
            if (saveKey)
                id3v2.InitialKey = string.IsNullOrWhiteSpace(key) ? null : key.Trim();

            // TagLib adds an empty ID3v1 tag to every MP3 it opens; don't write one the file didn't have
            if (!tagsOnDisk.HasFlag(TagLib.TagTypes.Id3v1))
                file.RemoveTags(TagLib.TagTypes.Id3v1);

            file.Save();
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    private void btnClose_Click(object sender, EventArgs e)
    {
        this.Close();
    }
}
