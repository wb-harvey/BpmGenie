using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace bpmGenie;

/// <summary>
/// Dialog for choosing which musical key detection algorithms to run, how to combine them
/// (single model, weighted probability ensemble, or majority/strict quorum), and whether to
/// analyze the full song or only the 60 s BPM window.
/// </summary>
public sealed class frmKeyAlgorithms : Form
{
    private readonly CheckedListBox _chkAlgorithms;
    private readonly RadioButton _rbEnsemble;
    private readonly RadioButton _rbQuorumFallback;
    private readonly RadioButton _rbStrictQuorum;
    private readonly NumericUpDown _numMinQuorum;
    private readonly Label _lblMinQuorum;
    private readonly CheckBox _chkFullSong;
    private readonly Label _lblHint;
    private readonly KeyAnalyzerKind[] _allKinds =
    [
        KeyAnalyzerKind.KeyNet,
        KeyAnalyzerKind.KeyNetTta,
        KeyAnalyzerKind.OpenKeyScan3,
        KeyAnalyzerKind.OpenKeyScan3Tta,
        KeyAnalyzerKind.ChromaDsp
    ];

    public List<KeyAnalyzerKind> SelectedKinds { get; private set; }
    public KeyCombinationMode CombinationMode { get; private set; }
    public int MinQuorum { get; private set; }
    public bool FullSongForKey { get; private set; }

    public frmKeyAlgorithms(
        IReadOnlyList<KeyAnalyzerKind> currentKinds,
        KeyCombinationMode currentMode,
        int currentMinQuorum,
        bool currentFullSong)
    {
        SelectedKinds = currentKinds.ToList();
        CombinationMode = currentMode;
        MinQuorum = currentMinQuorum;
        FullSongForKey = currentFullSong;

        Text = "Key Detection Algorithms & Quorum";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        BackColor = Color.FromArgb(40, 40, 45);
        ForeColor = Color.White;
        Font = new Font("Segoe UI", 9.5F);
        ClientSize = new Size(460, 435);

        var lblHeader = new Label
        {
            Text = "Select one or more key detection algorithms:",
            AutoSize = true,
            Location = new Point(18, 16),
            Font = new Font("Segoe UI", 10F, FontStyle.Bold),
            ForeColor = Color.FromArgb(235, 235, 240)
        };
        Controls.Add(lblHeader);

        _chkAlgorithms = new CheckedListBox
        {
            Location = new Point(18, 44),
            Size = new Size(424, 118),
            BackColor = Color.FromArgb(30, 30, 35),
            ForeColor = Color.White,
            BorderStyle = BorderStyle.FixedSingle,
            CheckOnClick = true
        };
        for (int i = 0; i < _allKinds.Length; i++)
        {
            KeyAnalyzerKind k = _allKinds[i];
            bool available = KeyAnalyzerFactory.IsAvailable(k);
            string label = KeyAnalyzerFactory.GetDisplayName(k) + (available ? "" : "  [model missing]");
            _chkAlgorithms.Items.Add(label, available && SelectedKinds.Contains(k));
        }
        _chkAlgorithms.ItemCheck += (_, e) =>
        {
            if (e.NewValue == CheckState.Checked && !KeyAnalyzerFactory.IsAvailable(_allKinds[e.Index]))
            {
                e.NewValue = CheckState.Unchecked;
                return;
            }
            BeginInvoke(UpdateQuorumBounds);
        };
        Controls.Add(_chkAlgorithms);

        // Quick preset buttons
        var btnPresetBest = MakeSmallButton("Best Ensemble (2)", 18, 168, 136);
        btnPresetBest.Click += (_, _) => ApplyPreset(
            [KeyAnalyzerKind.KeyNetTta, KeyAnalyzerKind.OpenKeyScan3Tta],
            KeyCombinationMode.WeightedProbability);
        Controls.Add(btnPresetBest);

        var btnPresetQuorum = MakeSmallButton("3-Way Quorum (3)", 162, 168, 136);
        btnPresetQuorum.Click += (_, _) => ApplyPreset(
            [KeyAnalyzerKind.KeyNetTta, KeyAnalyzerKind.OpenKeyScan3Tta, KeyAnalyzerKind.ChromaDsp],
            KeyCombinationMode.QuorumWithFallback);
        Controls.Add(btnPresetQuorum);

        var btnPresetFast = MakeSmallButton("Fastest (KeyNet)", 306, 168, 136);
        btnPresetFast.Click += (_, _) => ApplyPreset(
            [KeyAnalyzerKind.KeyNet],
            KeyCombinationMode.WeightedProbability);
        Controls.Add(btnPresetFast);

        var grpMode = new GroupBox
        {
            Text = "Combination / Quorum Rule (when 2+ algorithms are checked)",
            Location = new Point(18, 204),
            Size = new Size(424, 126),
            ForeColor = Color.FromArgb(200, 200, 210)
        };

        _rbEnsemble = new RadioButton
        {
            Text = "Weighted Probability Ensemble (highest MIREX overall)",
            AutoSize = true,
            Location = new Point(14, 24),
            ForeColor = Color.White,
            Checked = currentMode == KeyCombinationMode.WeightedProbability
        };
        _rbQuorumFallback = new RadioButton
        {
            Text = "Quorum Vote (fallback to probability blend on split)",
            AutoSize = true,
            Location = new Point(14, 48),
            ForeColor = Color.White,
            Checked = currentMode == KeyCombinationMode.QuorumWithFallback
        };
        _rbStrictQuorum = new RadioButton
        {
            Text = "Strict Quorum (leave key blank unless quorum agrees)",
            AutoSize = true,
            Location = new Point(14, 72),
            ForeColor = Color.White,
            Checked = currentMode == KeyCombinationMode.StrictQuorum
        };

        _lblMinQuorum = new Label
        {
            Text = "Minimum agreeing votes:",
            AutoSize = true,
            Location = new Point(32, 99),
            ForeColor = Color.FromArgb(200, 200, 210)
        };
        _numMinQuorum = new NumericUpDown
        {
            Location = new Point(195, 96),
            Size = new Size(56, 24),
            Minimum = 1,
            Maximum = Math.Max(1, _allKinds.Length),
            Value = Math.Clamp(currentMinQuorum > 0 ? currentMinQuorum : 2, 1, _allKinds.Length),
            BackColor = Color.FromArgb(30, 30, 35),
            ForeColor = Color.White
        };

        _rbEnsemble.CheckedChanged += (_, _) => UpdateQuorumControls();
        _rbQuorumFallback.CheckedChanged += (_, _) => UpdateQuorumControls();
        _rbStrictQuorum.CheckedChanged += (_, _) => UpdateQuorumControls();

        grpMode.Controls.AddRange([_rbEnsemble, _rbQuorumFallback, _rbStrictQuorum, _lblMinQuorum, _numMinQuorum]);
        Controls.Add(grpMode);

        _chkFullSong = new CheckBox
        {
            Text = "Analyze full song for key (recommended; uncheck for 60 s window)",
            AutoSize = true,
            Location = new Point(18, 340),
            ForeColor = Color.White,
            Checked = currentFullSong
        };
        Controls.Add(_chkFullSong);

        _lblHint = new Label
        {
            Text = "All checked algorithms' individual votes are kept and shown in the Votes column.",
            AutoSize = true,
            Location = new Point(18, 366),
            Font = new Font("Segoe UI", 8.5F),
            ForeColor = Color.FromArgb(165, 165, 175)
        };
        Controls.Add(_lblHint);

        var btnOk = new Button
        {
            Text = "OK",
            Location = new Point(268, 392),
            Size = new Size(84, 30),
            BackColor = Color.FromArgb(0, 120, 215),
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat,
            Font = new Font("Segoe UI", 9.5F, FontStyle.Bold)
        };
        btnOk.FlatAppearance.BorderSize = 0;
        btnOk.Click += BtnOk_Click;

        var btnCancel = new Button
        {
            Text = "Cancel",
            DialogResult = DialogResult.Cancel,
            Location = new Point(358, 392),
            Size = new Size(84, 30),
            BackColor = Color.FromArgb(80, 80, 80),
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat
        };
        btnCancel.FlatAppearance.BorderSize = 0;

        Controls.AddRange([btnOk, btnCancel]);
        AcceptButton = btnOk;
        CancelButton = btnCancel;

        UpdateQuorumBounds();
    }

    private static Button MakeSmallButton(string text, int x, int y, int width)
    {
        var btn = new Button
        {
            Text = text,
            Location = new Point(x, y),
            Size = new Size(width, 26),
            BackColor = Color.FromArgb(55, 55, 64),
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat,
            Font = new Font("Segoe UI", 8.5F)
        };
        btn.FlatAppearance.BorderSize = 0;
        return btn;
    }

    private void ApplyPreset(KeyAnalyzerKind[] kinds, KeyCombinationMode mode)
    {
        for (int i = 0; i < _allKinds.Length; i++)
        {
            bool check = kinds.Contains(_allKinds[i]) && KeyAnalyzerFactory.IsAvailable(_allKinds[i]);
            _chkAlgorithms.SetItemChecked(i, check);
        }

        _rbEnsemble.Checked = mode == KeyCombinationMode.WeightedProbability;
        _rbQuorumFallback.Checked = mode == KeyCombinationMode.QuorumWithFallback;
        _rbStrictQuorum.Checked = mode == KeyCombinationMode.StrictQuorum;
        UpdateQuorumBounds();
    }

    private void UpdateQuorumBounds()
    {
        int checkedCount = _chkAlgorithms.CheckedIndices.Count;
        int maxQ = Math.Max(1, checkedCount);
        _numMinQuorum.Maximum = maxQ;
        int majority = checkedCount <= 1 ? 1 : (checkedCount / 2) + 1;
        _numMinQuorum.Value = Math.Clamp(majority, 1, maxQ);
        UpdateQuorumControls();
    }

    private void UpdateQuorumControls()
    {
        bool multi = _chkAlgorithms.CheckedIndices.Count >= 2;
        bool quorumMode = multi && (_rbQuorumFallback.Checked || _rbStrictQuorum.Checked);
        _rbEnsemble.Enabled = multi;
        _rbQuorumFallback.Enabled = multi;
        _rbStrictQuorum.Enabled = multi;
        _lblMinQuorum.Enabled = quorumMode;
        _numMinQuorum.Enabled = quorumMode;
    }

    private void BtnOk_Click(object? sender, EventArgs e)
    {
        var chosen = new List<KeyAnalyzerKind>();
        foreach (int idx in _chkAlgorithms.CheckedIndices)
            chosen.Add(_allKinds[idx]);

        if (chosen.Count == 0)
        {
            MessageBox.Show(this, "Please select at least one key detection algorithm.",
                "Key Detection", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        SelectedKinds = chosen;
        CombinationMode = _rbStrictQuorum.Checked
            ? KeyCombinationMode.StrictQuorum
            : (_rbQuorumFallback.Checked ? KeyCombinationMode.QuorumWithFallback : KeyCombinationMode.WeightedProbability);
        MinQuorum = (int)_numMinQuorum.Value;
        FullSongForKey = _chkFullSong.Checked;
        DialogResult = DialogResult.OK;
        Close();
    }
}
