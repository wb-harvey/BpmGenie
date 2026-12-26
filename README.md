BPMgenie
========

BPMgenie is an open-source windows program designed to automatically detect the tempo (Beats Per Minute) and musical key of audio files. 
It is released under the MIT License.

FEATURES
--------
* Free software
* Very high-accuracy BPM detection with pluggable algorithms behind a standard `IBpmAnalyzer` interface:
  * **Beat This! (AI)** — C# port of `mosynthkey/beat_this_cpp` (CPJKU/beat_this ISMIR 2024 transformer model via ONNX Runtime + DirectML GPU acceleration, 128-band Slaney log-Mel spectrogram at 22050 Hz, with both Minimal peak-picking and madmom-compatible DBN Viterbi postprocessing)
  * **BpmGenie V2 (DSP)** — NWaves STFT, complex-domain onset detection, autocorrelation over 60–200 BPM with log-normal prior around 120 BPM, and fractional beat-period refinement (11025 Hz)
  * **BpmGenie V1 (Legacy)** — Original 1.0 hand-framed FFT + integer-lag autocorrelation algorithm preserved for regression verification
* Musical key detection behind a standard `IKeyAnalyzer` interface with selectable algorithms and quorum voting (`KeyAnalyzerFactory` & `EnsembleKeyAnalyzer`):
  * **KeyNet** (`a1ex90/MusicalKeyCNN`, `keynet.onnx`, Nf=20, 1.85 MB, MIT) — single-pass or with **Semitone TTA** (`-2..+2` semitones)
  * **OpenKeyScan3** (`rekordcloud/openkeyscan-analyzer`, `openkeyscan3.onnx`, Nf=64, 18.8 MB, MIT) — single-pass or with **Semitone TTA**
  * **Chroma Profile (DSP)** — clean-room MIT 12-pitch-class tuning-compensated chromagram + Shaath key profiles (zero ML)
  * Combine any subset via **Weighted Probability Ensemble**, **Quorum with Fallback**, or **Strict Quorum**, preserving every individual algorithm's vote and supporting Standard ID3v2 `TKEY` (`Am`, `C`, `F#m`), Camelot (`8A`, `8B`), and Open Key (`1m`, `1d`) notations
* Saves detected BPM (`TBPM`) and Key (`TKEY`) directly to ID3v2 tags without modifying other tags
* Uses FFmpeg to decode the first 60 seconds into mono 32-bit float PCM at the selected analyzer's sample rate
* Uses ONNX Runtime DirectML (MIT), NWaves (MIT), and TagLib# (LGPL)
* Open-source under the MIT License.

INSTALLATION
------------
There is no install package. 
You can download the compiled executable and supporting libraries from http://williamharvey.com/BpmGenie

USAGE
-----
Run the program. Bypass the stupid Windows smartscreen warnings, because it has no certificate.
1. Choose the BPM analyzer (Beat This! (AI), Beat This! DBN (AI), BpmGenie V2 (DSP), or BpmGenie V1 (Legacy)) and Key notation (Standard, Camelot, Open Key, or Off)
2. Click Select Folder
3. Navigate to the folder where you keep your MP3 files.
4. Click Select Folder and wait for it to scan
5. Click Apply to save BPM (`TBPM`) and Key (`TKEY`) values to ID3v2 tags
Close or repeat

LIBRARY

BpmGenie.Core (BpmGenie.Core.dll, net10.0, MIT) exposes standard `IBpmAnalyzer` and `IKeyAnalyzer` interfaces:
- `BeatThisAnalyzer` (`IBpmAnalyzer`, SampleRate = 22050 Hz; uses `models/beat_this.onnx`, DirectML GPU with CPU fallback)
- `BpmAnalyzerV2` (`IBpmAnalyzer`, SampleRate = 11025 Hz; static `BpmAnalyzerV2.Analyze(samples, ct)` preserved)
- `BpmAnalyzerV1` (`IBpmAnalyzer`, SampleRate = 11025 Hz; static `BpmAnalyzerV1.Analyze(samples, ct)` preserved)
- `MusicalKeyCnnAnalyzer` (`IKeyAnalyzer`, SampleRate = 11025 Hz; uses `models/keynet.onnx`, returns `KeyAnalysisResult` with `StandardKey`, `DisplayName`, `Camelot`, `OpenKey`, and `Confidence`)

TESTING
-------
Bench\bpmGenie.Bench is a console program that runs selected `IBpmAnalyzer` and `IKeyAnalyzer` implementations
over a folder of MP3s and compares them. It never writes to the files.
  bpmGenie.Bench <song folder> [--reference <csv>] [--out <folder>] [--analyzers v1,v2,beatthis,beatthis-dbn] [--key] [--limit <n>]
The reference CSV has one Name,BPM row per song (or multiple named detector columns), where Name is the file name without .mp3.
It writes results.csv (one row per song) and summary.txt (agreement, accuracy against reference, and timing).

LICENSE
-------
Copyright (c) 2026 William Harvey

bpmGenie is released under the MIT License: you may use, copy, modify, merge, publish, distribute, sublicense and/or sell copies of it, provided the copyright notice and permission notice are included. It is provided "as is", without warranty of any kind. See the LICENSE file for the full text.

bpmGenie ships with NWaves (MIT), TagLib# (LGPL 2.1) and an LGPL build of FFmpeg 9.1, each under its own license. The release's licenses folder has their notices and license texts (THIRD-PARTY-NOTICES.txt).

CONTRIBUTING
------------
Contributions are welcome! Check the project out on GitHib.

CONTACT
-------
Maintainer: junkmail@williamharvey.com
Project Link: https://github.com/wb-harvey/BpmGenie
