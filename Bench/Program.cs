using System.Diagnostics;
using System.Globalization;
using System.Text;
using bpmGenie;

namespace bpmGenie.Bench;

/// <summary>
/// Runs one or more <see cref="IBpmAnalyzer"/> implementations (V1, V2, BeatThis, BeatThis-DBN)
/// over a folder of songs, decoding each song once per distinct sample rate, and writes
/// results.csv (one row per song) and summary.txt. Never writes to the songs.
/// </summary>
static class Program
{
    private const string Usage =
        "Usage: bpmGenie.Bench <song folder> [--reference <csv>] [--out <folder>]\n" +
        "                      [--analyzers <list>] [--model <onnx>] [--ort-threads <n>] [--cpu]\n" +
        "                      [--key] [--key-analyzers <list>] [--key-mode <mode>] [--key-quorum <n>]\n" +
        "                      [--key-model <onnx>] [--key-format <fmt>] [--no-key-tta] [--key-window]\n" +
        "                      [--start <s>] [--duration <s>] [--jobs <n>] [--limit <n>]\n" +
        "\n" +
        "  --reference      CSV of Name,BPM where Name is the file name without .mp3\n" +
        "                   (default: <song folder>\\<folder name>.csv if it exists)\n" +
        "  --out            Results folder (default: bench-results\\<date-time>)\n" +
        "  --analyzers      Comma-separated BPM list: v1,v2,beatthis,beatthis-dbn,none\n" +
        "                   (default: v1,v2,beatthis,beatthis-dbn if model exists, else v1,v2)\n" +
        "  --model          Path to beat_this.onnx (default: auto-detected models\\beat_this.onnx)\n" +
        "  --key            Enable key detection (default: keynet-tta,oks3-tta ensemble, full song)\n" +
        "  --key-analyzers  Comma-separated key list: keynet,keynet-tta,oks3,oks3-tta,chroma\n" +
        "  --key-mode       ensemble (default), quorum (fallback on split), or strict-quorum\n" +
        "  --key-quorum     Minimum agreeing votes for quorum modes (default: strict majority)\n" +
        "  --key-model      Path to a single custom key ONNX model (overrides --key-analyzers)\n" +
        "  --no-key-tta     Disable semitone-shift TTA when using --key-model or default\n" +
        "  --key-window     Restrict key detection to the BPM --start/--duration window instead of full song\n" +
        "  --key-format     standard (default), camelot, or openkey\n" +
        "  --ort-threads    ONNX Runtime intra-op threads per worker (default: CPUs / jobs)\n" +
        "  --cpu            Disable DirectML GPU acceleration and force CPU inference\n" +
        "  --start          Seconds into each song to start decoding (default 0, as the app)\n" +
        "  --duration       Seconds to decode (default 60, as the app)\n" +
        "  --jobs           Songs analysed at once (default: half the CPU threads)\n" +
        "  --limit          Only the first n songs, by name";

    static async Task<int> Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "/?")
        {
            Console.WriteLine(Usage);
            return args.Length == 0 ? 1 : 0;
        }

        string songFolder = Path.GetFullPath(args[0]);
        string? referencePath = null;
        string? outFolder = null;
        string? analyzerList = null;
        string? modelPath = null;
        string? keyModelPath = null;
        string? keyAnalyzerList = null;
        KeyCombinationMode keyMode = KeyCombinationMode.WeightedProbability;
        int keyMinQuorum = 0;
        bool runKey = false;
        bool keyTta = true;
        bool keyFullSong = true;
        KeyNotation keyFormat = KeyNotation.Standard;
        int? ortThreads = null;
        bool useGpu = true;
        int startSeconds = 0;
        int durationSeconds = 60;
        int jobs = Math.Max(1, Environment.ProcessorCount / 2);
        int? limit = null;

        try
        {
            for (int i = 1; i < args.Length; i++)
            {
                if (args[i].Equals("--cpu", StringComparison.OrdinalIgnoreCase))
                {
                    useGpu = false;
                    continue;
                }
                if (args[i].Equals("--key", StringComparison.OrdinalIgnoreCase))
                {
                    runKey = true;
                    continue;
                }
                if (args[i].Equals("--no-key-tta", StringComparison.OrdinalIgnoreCase))
                {
                    keyTta = false;
                    continue;
                }
                if (args[i].Equals("--key-window", StringComparison.OrdinalIgnoreCase))
                {
                    keyFullSong = false;
                    continue;
                }
                string value = i + 1 < args.Length ? args[i + 1] : throw new ArgumentException($"{args[i]} needs a value");
                switch (args[i].ToLowerInvariant())
                {
                    case "--reference": referencePath = Path.GetFullPath(value); break;
                    case "--out": outFolder = Path.GetFullPath(value); break;
                    case "--analyzers": analyzerList = value; break;
                    case "--model": modelPath = Path.GetFullPath(value); break;
                    case "--key-analyzers": keyAnalyzerList = value; runKey = true; break;
                    case "--key-mode":
                        keyMode = value.Trim().ToLowerInvariant() switch
                        {
                            "ensemble" or "prob" or "probability" => KeyCombinationMode.WeightedProbability,
                            "quorum" or "quorum-fallback" => KeyCombinationMode.QuorumWithFallback,
                            "strict-quorum" or "strict" => KeyCombinationMode.StrictQuorum,
                            _ => throw new ArgumentException($"Unknown --key-mode '{value}'. Expected ensemble, quorum, or strict-quorum.")
                        };
                        runKey = true;
                        break;
                    case "--key-quorum": keyMinQuorum = Math.Max(1, int.Parse(value, CultureInfo.InvariantCulture)); runKey = true; break;
                    case "--key-model": keyModelPath = Path.GetFullPath(value); runKey = true; break;
                    case "--key-format":
                        keyFormat = value.Trim().ToLowerInvariant() switch
                        {
                            "standard" or "tkey" => KeyNotation.Standard,
                            "camelot" => KeyNotation.Camelot,
                            "openkey" or "open" => KeyNotation.OpenKey,
                            _ => throw new ArgumentException($"Unknown --key-format '{value}'. Expected standard, camelot, or openkey.")
                        };
                        runKey = true;
                        break;
                    case "--ort-threads": ortThreads = Math.Max(1, int.Parse(value, CultureInfo.InvariantCulture)); break;
                    case "--start": startSeconds = int.Parse(value, CultureInfo.InvariantCulture); break;
                    case "--duration": durationSeconds = int.Parse(value, CultureInfo.InvariantCulture); break;
                    case "--jobs": jobs = Math.Max(1, int.Parse(value, CultureInfo.InvariantCulture)); break;
                    case "--limit": limit = int.Parse(value, CultureInfo.InvariantCulture); break;
                    default: throw new ArgumentException($"Unknown option {args[i]}");
                }
                i++;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException)
        {
            Console.Error.WriteLine(ex.Message);
            Console.Error.WriteLine(Usage);
            return 1;
        }

        if (!Directory.Exists(songFolder))
        {
            Console.Error.WriteLine($"Song folder not found: {songFolder}");
            return 1;
        }

        if (referencePath == null)
        {
            string defaultReference = Path.Combine(songFolder, Path.GetFileName(songFolder.TrimEnd('\\')) + ".csv");
            if (File.Exists(defaultReference)) referencePath = defaultReference;
        }
        else if (!File.Exists(referencePath))
        {
            Console.Error.WriteLine($"Reference CSV not found: {referencePath}");
            return 1;
        }

        List<BpmAnalyzerKind> kinds;
        try
        {
            if (analyzerList != null)
            {
                if (analyzerList.Trim().Equals("none", StringComparison.OrdinalIgnoreCase))
                {
                    kinds = [];
                }
                else
                {
                    kinds = analyzerList.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Select(BpmAnalyzerFactory.ParseKind)
                        .Distinct()
                        .ToList();
                }
                if (kinds.Count == 0 && !runKey)
                    throw new ArgumentException("--analyzers must name at least one analyzer unless --key is specified.");
            }
            else
            {
                string candidateModel = modelPath ?? BeatThisAnalyzer.FindDefaultModelPath();
                kinds = File.Exists(candidateModel)
                    ? [BpmAnalyzerKind.V1, BpmAnalyzerKind.V2, BpmAnalyzerKind.BeatThis, BpmAnalyzerKind.BeatThisDbn]
                    : [BpmAnalyzerKind.V1, BpmAnalyzerKind.V2];
            }
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }

        int intraThreads = ortThreads ?? Math.Max(1, Environment.ProcessorCount / jobs);
        var beatThisOptions = new BeatThisOptions
        {
            ModelPath = modelPath,
            IntraOpNumThreads = intraThreads,
            InterOpNumThreads = 1,
            UseGpu = useGpu
        };

        var analyzers = new List<IBpmAnalyzer>(kinds.Count);
        BeatThisAnalyzer? primaryBeatThis = null;
        IKeyAnalyzer? keyAnalyzer = null;
        try
        {
            foreach (var kind in kinds)
            {
                if (kind is BpmAnalyzerKind.BeatThis or BpmAnalyzerKind.BeatThisDbn)
                {
                    bool useDbn = kind == BpmAnalyzerKind.BeatThisDbn;
                    if (primaryBeatThis == null)
                    {
                        primaryBeatThis = (BeatThisAnalyzer)BpmAnalyzerFactory.Create(kind, beatThisOptions);
                        analyzers.Add(primaryBeatThis);
                    }
                    else
                    {
                        analyzers.Add(primaryBeatThis.CreateCompanion(useDbn, beatThisOptions.DbnConfig));
                    }
                }
                else
                {
                    analyzers.Add(BpmAnalyzerFactory.Create(kind));
                }
            }

            if (runKey)
            {
                if (!string.IsNullOrWhiteSpace(keyModelPath))
                {
                    keyAnalyzer = new MusicalKeyCnnAnalyzer(new MusicalKeyCnnOptions
                    {
                        ModelPath = keyModelPath,
                        IntraOpNumThreads = intraThreads,
                        InterOpNumThreads = 1,
                        UseGpu = useGpu,
                        UseSemitoneTta = keyTta
                    });
                }
                else if (!string.IsNullOrWhiteSpace(keyAnalyzerList))
                {
                    var keyKinds = keyAnalyzerList
                        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Select(KeyAnalyzerFactory.ParseKind)
                        .Distinct()
                        .ToList();
                    keyAnalyzer = KeyAnalyzerFactory.CreateCombined(
                        keyKinds, keyMode, keyMinQuorum, useGpu: useGpu, intraOpNumThreads: intraThreads);
                }
                else
                {
                    var defaultKinds = new List<KeyAnalyzerKind>();
                    if (KeyAnalyzerFactory.IsAvailable(KeyAnalyzerKind.KeyNetTta))
                        defaultKinds.Add(keyTta ? KeyAnalyzerKind.KeyNetTta : KeyAnalyzerKind.KeyNet);
                    if (KeyAnalyzerFactory.IsAvailable(KeyAnalyzerKind.OpenKeyScan3Tta))
                        defaultKinds.Add(keyTta ? KeyAnalyzerKind.OpenKeyScan3Tta : KeyAnalyzerKind.OpenKeyScan3);
                    if (defaultKinds.Count == 0)
                        defaultKinds.Add(KeyAnalyzerKind.ChromaDsp);

                    keyAnalyzer = KeyAnalyzerFactory.CreateCombined(
                        defaultKinds, keyMode, keyMinQuorum, useGpu: useGpu, intraOpNumThreads: intraThreads);
                }
            }
        }
        catch (Exception ex)
        {
            keyAnalyzer?.Dispose();
            foreach (var a in analyzers) a.Dispose();
            Console.Error.WriteLine($"Failed to initialize analyzers: {ex.Message}");
            return 1;
        }

        try
        {
            return await RunBenchAsync(songFolder, referencePath, outFolder, analyzers, keyAnalyzer, keyFormat, keyFullSong, startSeconds, durationSeconds, jobs, limit);
        }
        finally
        {
            keyAnalyzer?.Dispose();
            // Dispose companions before the primary BeatThisAnalyzer that owns the ONNX session
            for (int i = analyzers.Count - 1; i >= 0; i--)
                analyzers[i].Dispose();
        }
    }

    private static async Task<int> RunBenchAsync(
        string songFolder,
        string? referencePath,
        string? outFolder,
        List<IBpmAnalyzer> analyzers,
        IKeyAnalyzer? keyAnalyzer,
        KeyNotation keyFormat,
        bool keyFullSong,
        int startSeconds,
        int durationSeconds,
        int jobs,
        int? limit)
    {
        outFolder ??= Path.GetFullPath(Path.Combine("bench-results", DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)));
        Directory.CreateDirectory(outFolder);

        var reference = referencePath != null ? ReferenceList.Load(referencePath) : ReferenceList.Empty;

        var files = Directory.GetFiles(songFolder, "*.mp3", SearchOption.AllDirectories)
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (limit.HasValue) files = files.Take(limit.Value).ToList();

        var rateSet = analyzers.Select(a => a.SampleRate).ToHashSet();
        if (keyAnalyzer != null && rateSet.Count == 0)
            rateSet.Add(keyAnalyzer.SampleRate);
        int[] sampleRates = rateSet.OrderBy(r => r).ToArray();
        string[] analyzerNames = analyzers.Select(a => a.Name).ToArray();
        string? ortProvider = analyzers.OfType<BeatThisAnalyzer>().FirstOrDefault()?.ExecutionProvider
            ?? (keyAnalyzer as MusicalKeyCnnAnalyzer)?.ExecutionProvider
            ?? (keyAnalyzer as EnsembleKeyAnalyzer)?.ExecutionProvider;

        Console.WriteLine($"Songs:     {songFolder} ({files.Count} MP3s)");
        Console.WriteLine($"Analyzers: {(analyzerNames.Length > 0 ? string.Join(", ", analyzerNames) : "none")}" +
            (keyAnalyzer != null ? $" + {keyAnalyzer.Name} ({keyFormat}, {(keyFullSong ? "full song" : $"{durationSeconds}s")})" : "") +
            (ortProvider != null ? $"  [ONNX: {ortProvider}]" : ""));
        Console.WriteLine($"Rates:     {string.Join(", ", sampleRates.Select(r => $"{r} Hz"))} mono");
        Console.WriteLine($"Reference: {(referencePath ?? "none")}" +
            (reference.Columns.Count > 0 ? $" ({reference.Rows} songs, {string.Join(", ", reference.Columns)})" : ""));
        Console.WriteLine($"Results:   {outFolder}");
        Console.WriteLine($"Analysing {startSeconds} s for {durationSeconds} s of each song, {jobs} at a time. Ctrl+C stops and keeps what is done.");

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        var results = new List<SongResult>(files.Count);
        var resultsLock = new object();
        int done = 0;
        var wallClock = Stopwatch.StartNew();
        bool canceled = false;

        try
        {
            await Parallel.ForEachAsync(files, new ParallelOptions { MaxDegreeOfParallelism = jobs, CancellationToken = cts.Token }, async (file, ct) =>
            {
                var result = await AnalyseSongAsync(file, songFolder, reference, analyzers, keyAnalyzer, keyFullSong, sampleRates, startSeconds, durationSeconds, ct);
                lock (resultsLock) results.Add(result);

                int count = Interlocked.Increment(ref done);
                if (count % 25 == 0 || count == files.Count)
                {
                    var elapsed = wallClock.Elapsed;
                    double secPerSong = elapsed.TotalSeconds / count;
                    var eta = TimeSpan.FromSeconds(secPerSong * (files.Count - count));
                    Console.WriteLine($"  {count,4} / {files.Count} ({100.0 * count / files.Count,5:F1}%)  elapsed {elapsed:h\\:mm\\:ss}  ETA ~{eta:h\\:mm\\:ss}  ({secPerSong:F2} s/song)");
                }
            });
        }
        catch (OperationCanceledException)
        {
            canceled = true;
        }

        wallClock.Stop();
        Console.WriteLine();

        results.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.File, b.File));

        string[] keyMemberNames = keyAnalyzer is EnsembleKeyAnalyzer ens
            ? ens.Members.Select(m => m.Name).ToArray()
            : [];

        string resultsPath = Path.Combine(outFolder, "results.csv");
        string summaryPath = Path.Combine(outFolder, "summary.txt");
        WriteResults(resultsPath, results, reference.Columns, analyzerNames, keyAnalyzer != null, keyMemberNames, keyFormat);

        string summary = Summary.Build(songFolder, files.Count, referencePath, reference, analyzerNames, keyAnalyzer?.Name, keyMemberNames, keyFormat, sampleRates, results,
            startSeconds, durationSeconds, jobs, wallClock.Elapsed, canceled);
        File.WriteAllText(summaryPath, summary, Encoding.UTF8);

        Console.WriteLine();
        Console.WriteLine(summary);
        Console.WriteLine($"Wrote {resultsPath}");
        Console.WriteLine($"Wrote {summaryPath}");
        return canceled ? 2 : 0;
    }

    private static async Task<SongResult> AnalyseSongAsync(
        string file,
        string songFolder,
        ReferenceList reference,
        List<IBpmAnalyzer> analyzers,
        IKeyAnalyzer? keyAnalyzer,
        bool keyFullSong,
        int[] sampleRates,
        int startSeconds,
        int durationSeconds,
        CancellationToken ct)
    {
        string name = Path.GetFileNameWithoutExtension(file);
        var (tagBpm, tagKey) = ReadTags(file);
        var result = new SongResult
        {
            File = Path.GetRelativePath(songFolder, file),
            References = reference.Find(name),
            Tag = tagBpm,
            KeyTag = tagKey,
            Estimates = new int?[analyzers.Count],
            FractionalBpms = new double?[analyzers.Count],
            AnalyzerMs = new double[analyzers.Count]
        };

        try
        {
            var signals = new Dictionary<int, float[]>(sampleRates.Length);
            float[]? fullKeySignal = null;
            var sw = Stopwatch.StartNew();
            if (analyzers.Count > 0)
            {
                foreach (int rate in sampleRates)
                {
                    signals[rate] = await AudioDecoder.DecodeAsync(file, ct, startSeconds, durationSeconds, rate);
                }
            }
            if (keyAnalyzer != null && (keyFullSong || !signals.ContainsKey(keyAnalyzer.SampleRate)))
            {
                fullKeySignal = await AudioDecoder.DecodeAsync(
                    file, ct,
                    startSeconds: keyFullSong ? null : startSeconds,
                    durationSeconds: keyFullSong ? null : durationSeconds,
                    sampleRate: keyAnalyzer.SampleRate);
            }
            result.DecodeMs = sw.Elapsed.TotalMilliseconds;

            // Share the neural network forward pass when multiple BeatThisAnalyzer modes are benchmarked together
            (float[] BeatLogits, float[] DownbeatLogits)? cachedBeatThisLogits = null;
            double cachedBeatThisInferMs = 0;

            for (int a = 0; a < analyzers.Count; a++)
            {
                IBpmAnalyzer analyzer = analyzers[a];
                float[] signal = signals[analyzer.SampleRate];

                if (analyzer is BeatThisAnalyzer bt)
                {
                    if (!cachedBeatThisLogits.HasValue)
                    {
                        sw.Restart();
                        cachedBeatThisLogits = bt.InferLogits(signal, ct);
                        cachedBeatThisInferMs = sw.Elapsed.TotalMilliseconds;
                    }

                    sw.Restart();
                    var (beatLogits, downbeatLogits) = cachedBeatThisLogits.Value;
                    BpmAnalysisResult res = bt.PostprocessLogits(beatLogits, downbeatLogits, ct);
                    double postMs = sw.Elapsed.TotalMilliseconds;

                    result.Estimates[a] = res.RoundedBpm;
                    result.FractionalBpms[a] = res.Bpm;
                    result.AnalyzerMs[a] = cachedBeatThisInferMs + postMs;
                }
                else
                {
                    sw.Restart();
                    BpmAnalysisResult res = analyzer.Analyze(signal, ct);
                    result.AnalyzerMs[a] = sw.Elapsed.TotalMilliseconds;
                    result.Estimates[a] = res.RoundedBpm;
                    result.FractionalBpms[a] = res.Bpm;
                }
            }

            if (keyAnalyzer != null)
            {
                float[] keySig = fullKeySignal ?? signals[keyAnalyzer.SampleRate];
                sw.Restart();
                result.KeyResult = keyAnalyzer.Analyze(keySig, keyAnalyzer.SampleRate, ct);
                result.KeyMs = sw.Elapsed.TotalMilliseconds;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            result.Error = ex.Message.ReplaceLineEndings(" ").Trim();
        }

        return result;
    }

    private static (int? Bpm, string? Key) ReadTags(string file)
    {
        try
        {
            using var tagFile = TagLib.File.Create(file);
            uint bpm = tagFile.Tag?.BeatsPerMinute ?? 0;
            string? key = null;
            if (tagFile.GetTag(TagLib.TagTypes.Id3v2) is TagLib.Id3v2.Tag id3v2 && !string.IsNullOrWhiteSpace(id3v2.InitialKey))
                key = id3v2.InitialKey.Trim();
            return (bpm > 0 ? (int)bpm : null, key);
        }
        catch
        {
            return (null, null);
        }
    }

    private static void WriteResults(
        string path,
        List<SongResult> results,
        IReadOnlyList<string> refColumns,
        string[] analyzerNames,
        bool hasKey,
        string[] keyMemberNames,
        KeyNotation keyFormat)
    {
        var sb = new StringBuilder();
        var header = new List<string> { "File" };
        header.AddRange(refColumns.Select(Csv.Field));
        header.Add("Tag");
        header.AddRange(analyzerNames.Select(Csv.Field));
        foreach (string col in refColumns)
        {
            foreach (string a in analyzerNames)
                header.Add(Csv.Field($"{a} vs {col}"));
        }
        if (hasKey)
        {
            header.Add("KeyTag");
            header.Add("Key");
            header.Add("KeyCamelot");
            header.Add("KeyVotes");
            header.Add("KeyQuorum");
            header.Add("KeyConfidence");
            foreach (string member in keyMemberNames)
                header.Add(Csv.Field($"Key_{member}"));
        }
        header.Add("DecodeMs");
        header.AddRange(analyzerNames.Select(a => Csv.Field($"{a}Ms")));
        if (hasKey) header.Add("KeyMs");
        header.Add("Error");

        sb.AppendJoin(',', header);
        sb.AppendLine();

        foreach (var r in results)
        {
            var row = new List<string>(header.Count) { Csv.Field(r.File) };
            row.AddRange(r.References.Select(Csv.Number));
            row.Add(Csv.Number(r.Tag));
            row.AddRange(r.Estimates.Select(e => Csv.Number(e)));

            for (int c = 0; c < r.References.Length; c++)
            {
                double? refBpm = r.References[c];
                for (int a = 0; a < analyzerNames.Length; a++)
                {
                    row.Add(r.Error == null && refBpm.HasValue
                        ? Accuracy.Classify(r.Estimates[a], refBpm.Value)
                        : "");
                }
            }

            if (hasKey)
            {
                var kr = r.Error == null ? r.KeyResult : null;
                row.Add(Csv.Field(r.KeyTag ?? ""));
                row.Add(Csv.Field(kr != null ? kr.Format(keyFormat) : ""));
                row.Add(Csv.Field(kr != null ? kr.Camelot : ""));
                row.Add(Csv.Field(kr is { TotalVotes: > 0 } ? $"{kr.AgreementCount}/{kr.TotalVotes}" : ""));
                row.Add(Csv.Field(kr != null ? (kr.HasQuorum ? "yes" : "no") : ""));
                row.Add(Csv.Number(kr is { HasKey: true } ? Math.Round(kr.Confidence, 4) : null));
                for (int m = 0; m < keyMemberNames.Length; m++)
                {
                    string memberKey = kr != null && m < kr.Votes.Count
                        ? kr.Votes[m].Result.Format(keyFormat)
                        : "";
                    row.Add(Csv.Field(memberKey));
                }
            }

            row.Add(Csv.Number(r.Error == null ? Math.Round(r.DecodeMs) : null));
            for (int a = 0; a < analyzerNames.Length; a++)
                row.Add(Csv.Number(r.Error == null ? Math.Round(r.AnalyzerMs[a]) : null));
            if (hasKey)
                row.Add(Csv.Number(r.Error == null ? Math.Round(r.KeyMs) : null));
            row.Add(Csv.Field(r.Error ?? ""));

            sb.AppendJoin(',', row);
            sb.AppendLine();
        }

        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));
    }
}

sealed class SongResult
{
    public string File { get; init; } = "";
    public double?[] References { get; init; } = [];
    public int? Tag { get; init; }
    public string? KeyTag { get; init; }
    public int?[] Estimates { get; init; } = [];
    public double?[] FractionalBpms { get; init; } = [];
    public KeyAnalysisResult? KeyResult { get; set; }
    public double DecodeMs { get; set; }
    public double[] AnalyzerMs { get; init; } = [];
    public double KeyMs { get; set; }
    public string? Error { get; set; }
}

sealed class ReferenceList
{
    public static readonly ReferenceList Empty = new([]);

    private readonly Dictionary<string, double?[]> _bpmsByName = new(StringComparer.OrdinalIgnoreCase);

    private ReferenceList(IReadOnlyList<string> columns) => Columns = columns;

    public IReadOnlyList<string> Columns { get; }
    public int Rows { get; private set; }
    public int Duplicates { get; private set; }

    public static ReferenceList Load(string path)
    {
        var rows = File.ReadLines(path)
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .Select(Csv.Parse)
            .ToList();

        bool hasHeader = rows.Count > 0 && rows[0].Count >= 2
            && rows[0][1].Trim().Length > 0
            && !double.TryParse(rows[0][1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out _);
        string[] columns = hasHeader
            ? rows[0].Skip(1).Select(c => c.Trim()).ToArray()
            : ["Reference"];

        var list = new ReferenceList(columns);
        foreach (var fields in rows.Skip(hasHeader ? 1 : 0))
        {
            string name = NormalizeName(fields[0]);
            if (name.Length == 0) continue;
            list.Rows++;

            var bpms = new double?[columns.Length];
            for (int c = 0; c < columns.Length && c + 1 < fields.Count; c++)
            {
                if (TryBpm(fields[c + 1], out double bpm)) bpms[c] = bpm;
            }

            if (!list._bpmsByName.TryAdd(name, bpms)) list.Duplicates++;
        }
        return list;
    }

    public double?[] Find(string name) =>
        _bpmsByName.TryGetValue(NormalizeName(name), out var bpms) ? bpms : new double?[Columns.Count];

    private static string NormalizeName(string name)
    {
        name = name.Trim();
        return name.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
    }

    private static bool TryBpm(string field, out double bpm) =>
        double.TryParse(field.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out bpm) && bpm > 0;
}

static class Accuracy
{
    public const string Exact = "exact";
    public const string Within1 = "within 1";
    public const string Within4Pct = "within 4%";
    public const string None = "no result";
    public const string Wrong = "wrong";

    public static readonly (double Factor, string Label)[] Multiples =
    [
        (2.0, "double"),
        (0.5, "half"),
        (3.0, "triple"),
        (1.0 / 3.0, "third"),
    ];

    public static string Classify(int? estimate, double reference)
    {
        if (!estimate.HasValue || estimate.Value <= 0) return None;

        double est = estimate.Value;
        double diff = Math.Abs(est - reference);

        if (diff <= 0.5) return Exact;
        if (diff <= 1.0) return Within1;
        if (diff <= 0.04 * reference) return Within4Pct;

        foreach (var (factor, label) in Multiples)
        {
            double target = reference * factor;
            if (Math.Abs(est - target) <= 0.04 * target) return label;
        }

        return Wrong;
    }
}

static class Summary
{
    public static string Build(
        string songFolder,
        int fileCount,
        string? referencePath,
        ReferenceList reference,
        string[] analyzerNames,
        string? keyAnalyzerName,
        string[] keyMemberNames,
        KeyNotation keyFormat,
        int[] sampleRates,
        List<SongResult> results,
        int startSeconds,
        int durationSeconds,
        int jobs,
        TimeSpan wallClock,
        bool canceled)
    {
        var sb = new StringBuilder();
        var ok = results.Where(r => r.Error == null).ToList();
        var errors = results.Where(r => r.Error != null).ToList();

        sb.AppendLine($"bpmGenie bench, {DateTime.Now:yyyy-MM-dd HH:mm}{(canceled ? "  (STOPPED EARLY)" : "")}");
        sb.AppendLine($"Songs:      {songFolder} ({fileCount} MP3s, {results.Count} analysed)");
        sb.AppendLine($"Analyzers:  {(analyzerNames.Length > 0 ? string.Join(", ", analyzerNames) : "none")}" +
            (keyAnalyzerName != null ? $" + {keyAnalyzerName} ({keyFormat})" : ""));
        if (referencePath != null)
        {
            int matched = ok.Count(r => r.References.Any(bpm => bpm.HasValue));
            sb.AppendLine($"Reference:  {referencePath}");
            sb.AppendLine($"            {reference.Rows} songs, {matched} with a BPM matched to an analysed MP3" +
                          (reference.Duplicates > 0 ? $", {reference.Duplicates} duplicate names ignored" : ""));
        }
        else
        {
            sb.AppendLine("Reference:  none");
        }
        sb.AppendLine($"Window:     {startSeconds} s for {durationSeconds} s, {string.Join("/", sampleRates.Select(r => $"{r} Hz"))} mono, {jobs} songs at a time");
        sb.AppendLine($"Errors:     {errors.Count} (see Error column in results.csv)");
        sb.AppendLine();

        if (analyzerNames.Length > 0)
        {
            // Pairwise comparisons (V1 vs V2, and V2 vs each BeatThis variant if present)
            int v1Idx = Array.IndexOf(analyzerNames, "V1");
            int v2Idx = Array.IndexOf(analyzerNames, "V2");
            if (v1Idx >= 0 && v2Idx >= 0)
                AppendPairwise(sb, analyzerNames[v1Idx], v1Idx, analyzerNames[v2Idx], v2Idx, ok, showLargest: false);

            int baseIdx = v2Idx >= 0 ? v2Idx : 0;
            for (int a = 0; a < analyzerNames.Length; a++)
            {
                if (a == baseIdx || (baseIdx == v2Idx && a == v1Idx)) continue;
                AppendPairwise(sb, analyzerNames[baseIdx], baseIdx, analyzerNames[a], a, ok, showLargest: true);
            }

            AppendAccuracy(sb, reference.Columns, analyzerNames, ok);

            if (v1Idx >= 0)
            {
                var tagged = ok.Where(r => r.Tag.HasValue).ToList();
                if (tagged.Count > 0)
                {
                    sb.AppendLine($"V1 vs BPM tags already in the files ({tagged.Count} tagged)");
                    sb.AppendLine($"  Same BPM          {Count(tagged.Count(r => r.Estimates[v1Idx] == r.Tag), tagged.Count)}");
                    sb.AppendLine();
                }
            }
        }

        if (keyAnalyzerName != null && ok.Count > 0)
        {
            int detected = ok.Count(r => r.KeyResult is { HasKey: true });
            int quorumMet = ok.Count(r => r.KeyResult is { HasQuorum: true });
            double avgConf = detected > 0
                ? ok.Where(r => r.KeyResult is { HasKey: true }).Average(r => r.KeyResult!.Confidence)
                : 0.0;
            sb.AppendLine($"Key detection ({keyAnalyzerName}, {ok.Count} songs)");
            sb.AppendLine($"  Key detected      {Count(detected, ok.Count)}  (avg confidence {avgConf:P1})");
            if (keyMemberNames.Length >= 2)
                sb.AppendLine($"  Quorum met        {Count(quorumMet, ok.Count)}");

            var keyTagged = ok.Where(r => MusicalKeyInfo.TryParseClassIndex(r.KeyTag, out _)).ToList();
            if (keyTagged.Count > 0)
            {
                sb.AppendLine($"  vs existing TKEY tags ({keyTagged.Count} tagged):");
                sb.AppendLine($"    {"Algorithm",-34} {"MIREX",7} {"Exact",7} {"Fifth",6} {"Rel",6} {"Par",6} {"Other",6} {"None",6}");
                AppendMirexRow(sb, keyAnalyzerName, keyTagged, r => r.KeyResult?.ClassIndex ?? -1);

                for (int m = 0; m < keyMemberNames.Length; m++)
                {
                    int mIdx = m;
                    AppendMirexRow(sb, $"  member: {keyMemberNames[mIdx]}", keyTagged,
                        r => r.KeyResult != null && mIdx < r.KeyResult.Votes.Count ? r.KeyResult.Votes[mIdx].Result.ClassIndex : -1);
                }

                // Also show accuracy specifically on tracks where quorum was met (if any split tracks exist)
                if (keyMemberNames.Length >= 2)
                {
                    var quorumTagged = keyTagged.Where(r => r.KeyResult is { HasQuorum: true, HasKey: true }).ToList();
                    if (quorumTagged.Count > 0 && quorumTagged.Count < keyTagged.Count)
                    {
                        AppendMirexRow(sb, $"  quorum-only ({quorumTagged.Count} songs)", quorumTagged,
                            r => r.KeyResult?.ClassIndex ?? -1);
                    }
                }
            }
            sb.AppendLine();
        }

        if (ok.Count > 0)
        {
            sb.AppendLine("Time per song (average)");
            sb.AppendLine($"  {"Decode",-16} {ok.Average(r => r.DecodeMs),8:F0} ms");
            for (int a = 0; a < analyzerNames.Length; a++)
            {
                int idx = a;
                sb.AppendLine($"  {analyzerNames[idx],-16} {ok.Average(r => r.AnalyzerMs[idx]),8:F0} ms");
            }
            if (keyAnalyzerName != null)
            {
                sb.AppendLine($"  {keyAnalyzerName,-16} {ok.Average(r => r.KeyMs),8:F0} ms");
            }
        }
        sb.AppendLine($"Total run time      {wallClock:h\\:mm\\:ss}");

        return sb.ToString();
    }

    private static void AppendMirexRow(StringBuilder sb, string label, List<SongResult> rows, Func<SongResult, int> getPred)
    {
        int correct = 0, fifth = 0, relative = 0, parallel = 0, other = 0, none = 0;
        foreach (var r in rows)
        {
            MusicalKeyInfo.TryParseClassIndex(r.KeyTag, out int refIdx);
            int predIdx = getPred(r);
            switch (MusicalKeyInfo.ClassifyMirex(predIdx, refIdx))
            {
                case "correct": correct++; break;
                case "fifth": fifth++; break;
                case "relative": relative++; break;
                case "parallel": parallel++; break;
                case "none": none++; break;
                default: other++; break;
            }
        }
        int n = rows.Count;
        double weighted = n > 0 ? (correct + 0.5 * fifth + 0.3 * relative + 0.2 * parallel) / n : 0;
        string display = label.Length > 34 ? label[..34] : label;
        sb.AppendLine(
            $"    {display,-34} {weighted * 100,6:F1}% {Percent(correct, n),7} {Percent(fifth, n),6} {Percent(relative, n),6} {Percent(parallel, n),6} {Percent(other, n),6} {Percent(none, n),6}");
    }

    private static void AppendPairwise(
        StringBuilder sb,
        string nameA,
        int idxA,
        string nameB,
        int idxB,
        List<SongResult> ok,
        bool showLargest)
    {
        sb.AppendLine($"{nameA} vs {nameB} ({ok.Count} songs)");
        int same = 0, byOne = 0, octave = 0, other = 0;
        foreach (var r in ok)
        {
            int a = r.Estimates[idxA] ?? 0;
            int b = r.Estimates[idxB] ?? 0;
            if (a == b) same++;
            else if (Math.Abs(a - b) == 1) byOne++;
            else if (a > 0 && b > 0 && (Math.Abs(b - 2.0 * a) <= 0.04 * 2.0 * a || Math.Abs(b - 0.5 * a) <= 0.04 * 0.5 * a)) octave++;
            else other++;
        }

        sb.AppendLine($"  Same BPM          {Count(same, ok.Count)}");
        sb.AppendLine($"  Differ by 1       {Count(byOne, ok.Count)}");
        sb.AppendLine($"  Double or half    {Count(octave, ok.Count)}");
        sb.AppendLine($"  Differ otherwise  {Count(other, ok.Count)}");

        if (showLargest)
        {
            var largest = ok.Where(r => r.Estimates[idxA] != r.Estimates[idxB])
                .OrderByDescending(r => Math.Abs((r.Estimates[idxA] ?? 0) - (r.Estimates[idxB] ?? 0)))
                .ThenBy(r => r.File, StringComparer.OrdinalIgnoreCase)
                .Take(15)
                .ToList();
            if (largest.Count > 0)
            {
                sb.AppendLine($"  Largest differences ({nameA} -> {nameB}):");
                foreach (var r in largest)
                    sb.AppendLine($"    {r.Estimates[idxA],4} -> {r.Estimates[idxB],-4} {r.File}");
            }
        }
        sb.AppendLine();
    }

    private static void AppendAccuracy(StringBuilder sb, IReadOnlyList<string> columns, string[] analyzerNames, List<SongResult> ok)
    {
        if (columns.Count == 0)
        {
            sb.AppendLine("Accuracy: no reference CSV.");
            sb.AppendLine();
            return;
        }

        string[] exact = [Accuracy.Exact];
        string[] withinOne = [.. exact, Accuracy.Within1];
        string[] withinFour = [.. withinOne, Accuracy.Within4Pct];
        string[] anyMultiple = [.. withinFour, .. Accuracy.Multiples.Select(m => m.Label)];
        string[] mistakes = [.. Accuracy.Multiples.Select(m => m.Label), Accuracy.Wrong, Accuracy.None];

        sb.AppendLine("Accuracy against reference (% of the songs with a BPM in that column; misses as song counts)");
        sb.AppendLine($"  {"",-22}{"Exact",8}  {"Within 1",8}  {"Within 4%",9}  {"4%/mult",9}  {"double",7}  {"half",6}  {"triple",6}  {"third",6}  {"wrong",6}  {"none",5}");

        for (int c = 0; c < columns.Count; c++)
        {
            var rows = ok.Where(r => r.References[c].HasValue).ToList();
            sb.AppendLine($"  {columns[c]} ({rows.Count} songs)");

            for (int a = 0; a < analyzerNames.Length; a++)
            {
                int aIdx = a;
                int cIdx = c;
                var classes = rows.Select(r => Accuracy.Classify(r.Estimates[aIdx], r.References[cIdx]!.Value)).ToList();

                sb.Append($"    {analyzerNames[aIdx],-20}");
                sb.Append($"{Percent(classes.Count(exact.Contains), classes.Count),8}  ");
                sb.Append($"{Percent(classes.Count(withinOne.Contains), classes.Count),8}  ");
                sb.Append($"{Percent(classes.Count(withinFour.Contains), classes.Count),9}  ");
                sb.Append($"{Percent(classes.Count(anyMultiple.Contains), classes.Count),9}  ");
                sb.Append($"{classes.Count(x => x == mistakes[0]),7}  ");
                sb.Append($"{classes.Count(x => x == mistakes[1]),6}  ");
                sb.Append($"{classes.Count(x => x == mistakes[2]),6}  ");
                sb.Append($"{classes.Count(x => x == mistakes[3]),6}  ");
                sb.Append($"{classes.Count(x => x == mistakes[4]),6}  ");
                sb.Append($"{classes.Count(x => x == mistakes[5]),5}");
                sb.AppendLine();
            }
        }
        sb.AppendLine();
    }

    private static string Percent(int n, int total) =>
        total == 0 ? "-" : $"{100.0 * n / total:F1}%";

    private static string Count(int n, int total) =>
        total == 0 ? $"{n}" : $"{n,5}  ({100.0 * n / total:F1}%)";
}

static class Csv
{
    public static string Field(string value) =>
        value.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;

    public static string Number(double? value) =>
        value.HasValue ? value.Value.ToString("0.##", CultureInfo.InvariantCulture) : "";

    public static List<string> Parse(string line)
    {
        var fields = new List<string>();
        var field = new StringBuilder();
        bool quoted = false;

        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < line.Length && line[i + 1] == '"') { field.Append('"'); i++; }
                else if (c == '"') quoted = false;
                else field.Append(c);
            }
            else if (c == '"') quoted = true;
            else if (c == ',') { fields.Add(field.ToString()); field.Clear(); }
            else field.Append(c);
        }

        fields.Add(field.ToString());
        return fields;
    }
}
