using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Fusion;
using GRL.Audio;
using UnityEditor;
using UnityEngine;
using UnityEngine.Audio;

namespace GRL.EditorTools
{
    /// <summary>
    /// Editor utility that synthesizes two seamless 4.0-second 44100 Hz 16-bit mono PCM WAV loops
    /// modeled on a 1/18-scale Traxxas LaTrax Desert Prerunner on EVA foam floor tiles, configures
    /// AudioImporter settings for Quest + WebGL parity, and wires RCCarSpatialAudio onto all active
    /// vehicle prefabs without altering Photon Fusion NetworkObject component order or bake state.
    /// </summary>
    public static class RCCarAudioGenerator
    {
        public const int SampleRate = 44100;
        public const double DurationSeconds = 4.0;
        public const int TotalSamples = 176400; // 44100 * 4.0 exactly
        public const int ExpectedWavBytes = 44 + (TotalSamples * 2); // 352,844 bytes

        public const string DrivetrainWavAssetPath = "Assets/Audio/RC_DrivetrainLoop.wav";
        public const string TireScrubWavAssetPath = "Assets/Audio/RC_FoamTireScrubLoop.wav";
        public const string MachineSfxGroupName = "MachineSFX";

        private static readonly string[] VehiclePrefabPaths =
        {
            "Assets/Prefabs/Cars/LiveCar.prefab",
            "Assets/Prefabs/Cars/GhostCar.prefab",
            "Assets/Prefabs/Cars/SimCar.prefab"
        };

        [MenuItem("Tools/GRL/Audio/Generate RC Car Audio Stems & Wire Prefabs")]
        public static void GenerateAndWireMenu()
        {
            GenerateAudioStemsInternal();
            WireVehiclePrefabsInternal();
            RunVerificationSelfTest();
            Debug.Log("[RCCarAudioGenerator] Audio generation, prefab wiring, and self-test PASSED.");
        }

        [MenuItem("Tools/GRL/Audio/Generate RC Car WAV Loops Only")]
        public static void GenerateOnlyMenu()
        {
            GenerateAudioStemsInternal();
            Debug.Log("[RCCarAudioGenerator] WAV loop generation & import verification PASSED.");
        }

        [MenuItem("Tools/GRL/Audio/Wire RCCarSpatialAudio to Vehicle Prefabs")]
        public static void WirePrefabsOnlyMenu()
        {
            WireVehiclePrefabsInternal();
            RunVerificationSelfTest();
            Debug.Log("[RCCarAudioGenerator] Vehicle prefab wiring & verification PASSED.");
        }

        public static void GenerateAndWireFromBatch()
        {
            try
            {
                GenerateAudioStemsInternal();
                WireVehiclePrefabsInternal();
                RunVerificationSelfTest();
                Debug.Log("[RCCarAudioGenerator] BATCH COMPLETE: WAV stems generated, AudioImporter configured, all vehicle prefabs wired, and self-test PASSED.");
            }
            catch (Exception ex)
            {
                Debug.LogError($"[RCCarAudioGenerator] FAILED: {ex}");
                if (Application.isBatchMode)
                {
                    EditorApplication.Exit(1);
                }
                throw;
            }
        }

        public static void GenerateAudioStemsInternal()
        {
            string audioDirAbsolute = Path.GetFullPath(Path.Combine(Application.dataPath, "Audio"));
            if (!Directory.Exists(audioDirAbsolute))
            {
                Directory.CreateDirectory(audioDirAbsolute);
            }

            // 1. Synthesize 1/18 RC Drivetrain Loop (-2.0 dBFS peak)
            double[] drivetrainSamples = SynthesizeDrivetrainLoop();
            VerifySeamlessBuffer("RC_DrivetrainLoop", drivetrainSamples, targetPeakDbfs: -2.0, strictSecondDiff: true);
            string drivetrainAbsPath = Path.GetFullPath(Path.Combine(Application.dataPath, "Audio/RC_DrivetrainLoop.wav"));
            WriteMono16BitWav(drivetrainAbsPath, drivetrainSamples, SampleRate);

            // 2. Synthesize EVA Foam Tire Scrub Loop (-3.0 dBFS peak)
            double[] tireScrubSamples = SynthesizeFoamTireScrubLoop();
            VerifySeamlessBuffer("RC_FoamTireScrubLoop", tireScrubSamples, targetPeakDbfs: -3.0, strictSecondDiff: false);
            string tireScrubAbsPath = Path.GetFullPath(Path.Combine(Application.dataPath, "Audio/RC_FoamTireScrubLoop.wav"));
            WriteMono16BitWav(tireScrubAbsPath, tireScrubSamples, SampleRate);

            // 3. Refresh AssetDatabase and enforce zero-latency Quest/WebGL AudioImporter settings
            AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);

            ConfigureAudioClipImporter(DrivetrainWavAssetPath);
            ConfigureAudioClipImporter(TireScrubWavAssetPath);

            AssetDatabase.SaveAssets();

            // 4. Verify imported AudioClip assets
            VerifyImportedAudioClip(DrivetrainWavAssetPath);
            VerifyImportedAudioClip(TireScrubWavAssetPath);

            long drivetrainSize = new FileInfo(drivetrainAbsPath).Length;
            long tireScrubSize = new FileInfo(tireScrubAbsPath).Length;
            Debug.Log(
                $"[RCCarAudioGenerator] Synthesized & imported seamless 4.0s mono loops:\n" +
                $"  - {DrivetrainWavAssetPath} ({drivetrainSize:N0} bytes, -2.0 dBFS peak)\n" +
                $"  - {TireScrubWavAssetPath} ({tireScrubSize:N0} bytes, -3.0 dBFS peak)");
        }

        /// <summary>
        /// Synthesizes a 4.0s seamless 44100 Hz drivetrain loop modeled on a 1/18 Traxxas LaTrax Desert Prerunner
        /// at steady reference cruise (~0.85 m/s) with exact integer-cycle frequencies over 4.000s:
        ///   - 390.0 Hz band-limited saw/triangle blend (0.42) + 780.0 Hz (0.28) + 1170.0 Hz (0.14), lightly waveshaped
        ///   - 2145.0 Hz (0.09) + 2925.0 Hz (0.04) brushed DC commutator / ESC whine
        ///   - 13.0 Hz (5% AM) drivetrain torque ripple
        ///   - Peak normalized to -2.0 dBFS
        /// </summary>
        private static double[] SynthesizeDrivetrainLoop()
        {
            double[] buffer = new double[TotalSamples];

            const double twoPi = 2.0 * Math.PI;
            const double fFund = 390.0;   // 1,560 exact cycles in 4.0s
            const double fH2 = 780.0;     // 3,120 exact cycles in 4.0s
            const double fH3 = 1170.0;    // 4,680 exact cycles in 4.0s
            const double fEsc1 = 2145.0;  // 8,580 exact cycles in 4.0s
            const double fEsc2 = 2925.0;  // 11,700 exact cycles in 4.0s
            const double fRipple = 13.0;  // 52 exact cycles in 4.0s

            // Precompute band-limited sawtooth & triangle normalization constants (harmonics 1..14; max 5460 Hz << Nyquist)
            const int maxSawHarmonics = 14;
            double[] sawWeights = new double[maxSawHarmonics + 1];
            double[] triWeights = new double[maxSawHarmonics + 1];
            for (int k = 1; k <= maxSawHarmonics; k++)
            {
                // Lanczos sigma factor eliminates Gibbs ringing while keeping warm gear-tooth bite
                double x = Math.PI * k / (maxSawHarmonics + 1.0);
                double sigma = Math.Sin(x) / x;
                sawWeights[k] = (2.0 / Math.PI) * (sigma / k) * ((k % 2 == 1) ? 1.0 : -1.0);

                if (k % 2 == 1)
                {
                    double sign = (((k - 1) / 2) % 2 == 0) ? 1.0 : -1.0;
                    triWeights[k] = (8.0 / (Math.PI * Math.PI)) * (sign / (k * k));
                }
            }

            // Compute exact peak of one fundamental cycle for clean 0.42 amplitude scaling
            double blendPeak = 0.0;
            for (int s = 0; s < 512; s++)
            {
                double phase = twoPi * s / 512.0;
                double saw = 0.0;
                double tri = 0.0;
                for (int k = 1; k <= maxSawHarmonics; k++)
                {
                    double sinK = Math.Sin(k * phase);
                    saw += sawWeights[k] * sinK;
                    if (triWeights[k] != 0.0)
                    {
                        tri += triWeights[k] * sinK;
                    }
                }
                double v = Math.Abs(0.5 * saw + 0.5 * tri);
                if (v > blendPeak) blendPeak = v;
            }
            double blendNorm = blendPeak > 1e-9 ? (1.0 / blendPeak) : 1.0;
            double tanhNorm = 1.0 / Math.Tanh(1.45);

            for (int i = 0; i < TotalSamples; i++)
            {
                double t = (double)i / SampleRate;
                double fundPhase = twoPi * fFund * t;

                double saw = 0.0;
                double tri = 0.0;
                for (int k = 1; k <= maxSawHarmonics; k++)
                {
                    double sinK = Math.Sin(k * fundPhase);
                    saw += sawWeights[k] * sinK;
                    if (triWeights[k] != 0.0)
                    {
                        tri += triWeights[k] * sinK;
                    }
                }

                double fundBlend = (0.5 * saw + 0.5 * tri) * blendNorm * 0.42;
                double h2 = 0.28 * Math.Sin(twoPi * fH2 * t + 0.35);
                double h3 = 0.14 * Math.Sin(twoPi * fH3 * t + 0.80);

                // Light asymmetric soft waveshaping for plastic spur / metal pinion gear-tooth rasp
                double gearMesh = fundBlend + h2 + h3;
                double shapedGear = (Math.Tanh(gearMesh * 1.45) * tanhNorm) + (0.04 * gearMesh * gearMesh);

                // Brushed DC motor commutator / ESC whine
                double motorWhine =
                    (0.09 * Math.Sin(twoPi * fEsc1 * t)) +
                    (0.04 * Math.Sin(twoPi * fEsc2 * t + 0.60));

                // Subtle 13.0 Hz (5% AM) integer-cycle drivetrain torque ripple
                double torqueRipple = 1.0 + (0.05 * Math.Sin(twoPi * fRipple * t));

                buffer[i] = (shapedGear + motorWhine) * torqueRipple;
            }

            RemoveDcOffset(buffer);
            PeakNormalizeDbfs(buffer, -2.0);
            return buffer;
        }

        /// <summary>
        /// Synthesizes a 4.0s seamless 44100 Hz mono EVA foam tire scrub loop:
        ///   - Periodic circular-filtered pink noise band centered around 180-420 Hz (foam surface rub)
        ///   - Softer periodic 900-1600 Hz band (lateral rubber scrub sheen)
        ///   - Subtle periodic 19.0 Hz amplitude flutter (76 exact integer cycles) simulating interlocking tile seams
        ///   - Peak normalized to -3.0 dBFS
        /// </summary>
        private static double[] SynthesizeFoamTireScrubLoop()
        {
            var rng = new System.Random(202718);
            double[] white = new double[TotalSamples];
            for (int i = 0; i < TotalSamples; i++)
            {
                white[i] = (rng.NextDouble() * 2.0) - 1.0;
            }

            // 1. Periodic Paul Kellet 7-pole pink noise filter (2 circular passes => steady-state exact loop wrap)
            double[] pink = ApplyCircularPinkFilter(white);

            // 2. Band 1: 180-420 Hz EVA foam surface rub (fc = sqrt(180*420) ~ 275 Hz, Q = 1.15, 2 cascaded biquads)
            double[] foamBand = ApplyCircularCascadedBandpass(pink, centerHz: 275.0, q: 1.15, stages: 2);
            NormalizeRms(foamBand, targetRms: 0.78);

            // 3. Band 2: 900-1600 Hz lateral rubber scrub sheen (fc = sqrt(900*1600) = 1200 Hz, Q = 1.71, 2 cascaded biquads)
            double[] scrubSheen = ApplyCircularCascadedBandpass(pink, centerHz: 1200.0, q: 1.71, stages: 2);
            NormalizeRms(scrubSheen, targetRms: 0.26);

            // 4. Blend + periodic 19.0 Hz interlocking foam tile seam flutter (76 exact integer cycles in 4.0s)
            double[] output = new double[TotalSamples];
            const double twoPi = 2.0 * Math.PI;
            const double fSeamFlutter = 19.0;

            for (int i = 0; i < TotalSamples; i++)
            {
                double t = (double)i / SampleRate;
                double seamFlutter = 1.0 + (0.10 * Math.Sin(twoPi * fSeamFlutter * t));
                output[i] = (foamBand[i] + scrubSheen[i]) * seamFlutter;
            }

            RemoveDcOffset(output);
            PeakNormalizeDbfs(output, -3.0);
            return output;
        }

        private static double[] ApplyCircularPinkFilter(double[] white)
        {
            int n = white.Length;
            double[] pink = new double[n];
            double b0 = 0.0, b1 = 0.0, b2 = 0.0, b3 = 0.0, b4 = 0.0, b5 = 0.0, b6 = 0.0;

            // Pass 0 warms up all 7 IIR poles over a full 4.0s period; Pass 1 captures periodic steady-state output.
            for (int pass = 0; pass < 2; pass++)
            {
                for (int i = 0; i < n; i++)
                {
                    double w = white[i];
                    b0 = (0.99886 * b0) + (w * 0.0555179);
                    b1 = (0.99332 * b1) + (w * 0.0750759);
                    b2 = (0.96900 * b2) + (w * 0.1538520);
                    b3 = (0.86650 * b3) + (w * 0.3104856);
                    b4 = (0.55000 * b4) + (w * 0.5329522);
                    b5 = (-0.7616 * b5) - (w * 0.0168980);
                    double sample = b0 + b1 + b2 + b3 + b4 + b5 + b6 + (w * 0.5362);
                    b6 = w * 0.115926;

                    if (pass == 1)
                    {
                        pink[i] = sample;
                    }
                }
            }

            return pink;
        }

        private static double[] ApplyCircularCascadedBandpass(double[] input, double centerHz, double q, int stages)
        {
            // RBJ Audio EQ Cookbook constant-0-dB-peak-gain bandpass biquad
            double w0 = 2.0 * Math.PI * centerHz / SampleRate;
            double cosW0 = Math.Cos(w0);
            double sinW0 = Math.Sin(w0);
            double alpha = sinW0 / (2.0 * q);

            double a0 = 1.0 + alpha;
            double b0 = alpha / a0;
            double b1 = 0.0;
            double b2 = -alpha / a0;
            double a1 = (-2.0 * cosW0) / a0;
            double a2 = (1.0 - alpha) / a0;

            double[] current = input;
            int n = input.Length;

            for (int s = 0; s < stages; s++)
            {
                double[] next = new double[n];
                double x1 = 0.0, x2 = 0.0, y1 = 0.0, y2 = 0.0;

                // 2 circular passes guarantee machine-epsilon periodic steady state at i = 0 and i = n - 1
                for (int pass = 0; pass < 2; pass++)
                {
                    for (int i = 0; i < n; i++)
                    {
                        double x0 = current[i];
                        double y0 = (b0 * x0) + (b1 * x1) + (b2 * x2) - (a1 * y1) - (a2 * y2);
                        x2 = x1;
                        x1 = x0;
                        y2 = y1;
                        y1 = y0;

                        if (pass == 1)
                        {
                            next[i] = y0;
                        }
                    }
                }

                current = next;
            }

            return current;
        }

        private static void RemoveDcOffset(double[] samples)
        {
            double sum = 0.0;
            for (int i = 0; i < samples.Length; i++)
            {
                sum += samples[i];
            }

            double mean = sum / samples.Length;
            for (int i = 0; i < samples.Length; i++)
            {
                samples[i] -= mean;
            }
        }

        private static void NormalizeRms(double[] samples, double targetRms)
        {
            double sumSq = 0.0;
            for (int i = 0; i < samples.Length; i++)
            {
                sumSq += samples[i] * samples[i];
            }

            double rms = Math.Sqrt(sumSq / samples.Length);
            if (rms <= 1e-12) return;

            double scale = targetRms / rms;
            for (int i = 0; i < samples.Length; i++)
            {
                samples[i] *= scale;
            }
        }

        private static void PeakNormalizeDbfs(double[] samples, double targetDbfs)
        {
            double peak = 0.0;
            for (int i = 0; i < samples.Length; i++)
            {
                double abs = Math.Abs(samples[i]);
                if (abs > peak) peak = abs;
            }

            if (peak <= 1e-12)
            {
                throw new InvalidOperationException("Synthesized audio buffer is silent.");
            }

            double targetPeak = Math.Pow(10.0, targetDbfs / 20.0);
            double scale = targetPeak / peak;
            for (int i = 0; i < samples.Length; i++)
            {
                samples[i] = Math.Max(-1.0, Math.Min(1.0, samples[i] * scale));
            }
        }

        private static void VerifySeamlessBuffer(string label, double[] samples, double targetPeakDbfs, bool strictSecondDiff)
        {
            if (samples.Length != TotalSamples)
            {
                throw new InvalidOperationException($"{label}: expected {TotalSamples} samples, got {samples.Length}.");
            }

            double peak = 0.0;
            double maxAdjDelta = 0.0;
            double sumAdjDeltaSq = 0.0;
            double maxSecondDiff = 0.0;

            for (int i = 0; i < samples.Length; i++)
            {
                double abs = Math.Abs(samples[i]);
                if (abs > peak) peak = abs;

                if (i > 0)
                {
                    double d = Math.Abs(samples[i] - samples[i - 1]);
                    if (d > maxAdjDelta) maxAdjDelta = d;
                    sumAdjDeltaSq += d * d;
                }

                if (i >= 2)
                {
                    double dd = Math.Abs(samples[i] - (2.0 * samples[i - 1]) + samples[i - 2]);
                    if (dd > maxSecondDiff) maxSecondDiff = dd;
                }
            }

            double measuredDbfs = 20.0 * Math.Log10(Math.Max(1e-12, peak));
            if (Math.Abs(measuredDbfs - targetPeakDbfs) > 0.05)
            {
                throw new InvalidOperationException($"{label}: peak {measuredDbfs:F3} dBFS != target {targetPeakDbfs:F2} dBFS.");
            }

            double boundaryDelta = Math.Abs(samples[0] - samples[samples.Length - 1]);
            double rmsAdjDelta = Math.Sqrt(sumAdjDeltaSq / (samples.Length - 1));
            double boundarySecondDiff = Math.Abs(samples[1] - (2.0 * samples[0]) + samples[samples.Length - 1]);

            if (boundaryDelta > maxAdjDelta * 1.05)
            {
                throw new InvalidOperationException(
                    $"{label}: loop boundary discontinuity detected (boundaryDelta={boundaryDelta:F6} > maxAdjDelta={maxAdjDelta:F6}).");
            }

            if (strictSecondDiff && boundarySecondDiff > maxSecondDiff * 1.05)
            {
                throw new InvalidOperationException(
                    $"{label}: loop boundary slope kink detected (boundarySecondDiff={boundarySecondDiff:F6} > maxSecondDiff={maxSecondDiff:F6}).");
            }

            Debug.Log(
                $"[RCCarAudioGenerator] Seamless check PASSED for {label} | peak={measuredDbfs:F2} dBFS | " +
                $"wrapDelta={boundaryDelta:F6} (rmsAdj={rmsAdjDelta:F6}, maxAdj={maxAdjDelta:F6}) | wrap2ndDiff={boundarySecondDiff:F6}");
        }

        private static void WriteMono16BitWav(string absolutePath, double[] samples, int sampleRate)
        {
            const short numChannels = 1;
            const short bitsPerSample = 16;
            int byteRate = sampleRate * numChannels * (bitsPerSample / 8);
            short blockAlign = (short)(numChannels * (bitsPerSample / 8));
            int dataSize = samples.Length * blockAlign;
            int riffChunkSize = 36 + dataSize;

            using (var fs = new FileStream(absolutePath, FileMode.Create, FileAccess.Write))
            using (var bw = new BinaryWriter(fs, Encoding.ASCII))
            {
                bw.Write(Encoding.ASCII.GetBytes("RIFF"));
                bw.Write(riffChunkSize);
                bw.Write(Encoding.ASCII.GetBytes("WAVE"));

                bw.Write(Encoding.ASCII.GetBytes("fmt "));
                bw.Write(16); // PCM fmt chunk size
                bw.Write((short)1); // AudioFormat = 1 (PCM)
                bw.Write(numChannels);
                bw.Write(sampleRate);
                bw.Write(byteRate);
                bw.Write(blockAlign);
                bw.Write(bitsPerSample);

                bw.Write(Encoding.ASCII.GetBytes("data"));
                bw.Write(dataSize);

                for (int i = 0; i < samples.Length; i++)
                {
                    double clamped = Math.Max(-1.0, Math.Min(1.0, samples[i]));
                    short pcm = (short)Math.Round(clamped * 32767.0);
                    bw.Write(pcm);
                }
            }

            long actualBytes = new FileInfo(absolutePath).Length;
            if (actualBytes != ExpectedWavBytes)
            {
                throw new InvalidOperationException($"WAV size mismatch for '{absolutePath}': expected {ExpectedWavBytes}, got {actualBytes}.");
            }
        }

        private static void ConfigureAudioClipImporter(string assetPath)
        {
            AudioImporter importer = AssetImporter.GetAtPath(assetPath) as AudioImporter;
            if (importer == null)
            {
                throw new InvalidOperationException($"AudioImporter not found at '{assetPath}'.");
            }

            importer.forceToMono = true;
            importer.loadInBackground = false;

            AudioImporterSampleSettings settings = importer.defaultSampleSettings;
            settings.loadType = AudioClipLoadType.DecompressOnLoad;
            settings.preloadAudioData = true;
            importer.defaultSampleSettings = settings;

            importer.SaveAndReimport();
        }

        private static void VerifyImportedAudioClip(string assetPath)
        {
            AudioClip clip = AssetDatabase.LoadAssetAtPath<AudioClip>(assetPath);
            if (clip == null)
            {
                throw new InvalidOperationException($"Failed to load imported AudioClip at '{assetPath}'.");
            }

            if (clip.channels != 1 || clip.frequency != SampleRate || clip.samples != TotalSamples)
            {
                throw new InvalidOperationException(
                    $"AudioClip '{assetPath}' format mismatch: channels={clip.channels}, freq={clip.frequency}, samples={clip.samples}.");
            }

            if (clip.loadType != AudioClipLoadType.DecompressOnLoad || clip.loadInBackground)
            {
                throw new InvalidOperationException(
                    $"AudioClip '{assetPath}' import settings mismatch: loadType={clip.loadType}, loadInBackground={clip.loadInBackground}.");
            }

            Debug.Log(
                $"[RCCarAudioGenerator] Verified AudioClip '{assetPath}': " +
                $"channels={clip.channels}, freq={clip.frequency} Hz, samples={clip.samples}, length={clip.length:F3}s, " +
                $"loadType={clip.loadType}, loadInBackground={clip.loadInBackground}.");
        }

        public static void WireVehiclePrefabsInternal()
        {
            AudioClip drivetrainClip = AssetDatabase.LoadAssetAtPath<AudioClip>(DrivetrainWavAssetPath);
            AudioClip tireScrubClip = AssetDatabase.LoadAssetAtPath<AudioClip>(TireScrubWavAssetPath);

            if (drivetrainClip == null || tireScrubClip == null)
            {
                throw new InvalidOperationException(
                    $"Missing generated AudioClips ({DrivetrainWavAssetPath} or {TireScrubWavAssetPath}). Run generation first.");
            }

            ResolveProjectMachineSfxMixer(out AudioMixer projectMixer, out AudioMixerGroup machineSfxGroup);
            if (machineSfxGroup != null)
            {
                Debug.Log($"[RCCarAudioGenerator] Found project AudioMixer '{projectMixer.name}' with group '{machineSfxGroup.name}'.");
            }
            else
            {
                Debug.Log("[RCCarAudioGenerator] No project AudioMixer asset with 'MachineSFX' group present; leaving optional mixer reference unassigned (group name defaults to 'MachineSFX').");
            }

            foreach (string prefabPath in VehiclePrefabPaths)
            {
                WireSingleVehiclePrefab(prefabPath, drivetrainClip, tireScrubClip, projectMixer, machineSfxGroup);
            }

            AssetDatabase.SaveAssets();
        }

        private static void WireSingleVehiclePrefab(
            string prefabPath,
            AudioClip drivetrainClip,
            AudioClip tireScrubClip,
            AudioMixer projectMixer,
            AudioMixerGroup machineSfxGroup)
        {
            GameObject prefabRoot = PrefabUtility.LoadPrefabContents(prefabPath);
            if (prefabRoot == null)
            {
                throw new InvalidOperationException($"Failed to load vehicle prefab at '{prefabPath}'.");
            }

            try
            {
                // Capture BEFORE state of NetworkObject and existing component order
                NetworkObject netObj = prefabRoot.GetComponent<NetworkObject>();
                uint beforeSortKey = netObj != null ? netObj.SortKey : 0u;
                uint beforeFlags = netObj != null ? (uint)netObj.Flags : 0u;
                int beforeNetBehaviourCount = netObj != null && netObj.NetworkedBehaviours != null
                    ? netObj.NetworkedBehaviours.Length
                    : 0;

                Component[] beforeComponents = prefabRoot.GetComponents<Component>();
                var beforeTypesExcludingAudio = new List<Type>(beforeComponents.Length);
                for (int i = 0; i < beforeComponents.Length; i++)
                {
                    if (beforeComponents[i] != null && !(beforeComponents[i] is RCCarSpatialAudio))
                    {
                        beforeTypesExcludingAudio.Add(beforeComponents[i].GetType());
                    }
                }

                // Append RCCarSpatialAudio cleanly at the end of root component list (never alters NetworkObject order)
                RCCarSpatialAudio spatialAudio = prefabRoot.GetComponent<RCCarSpatialAudio>();
                if (spatialAudio == null)
                {
                    spatialAudio = prefabRoot.AddComponent<RCCarSpatialAudio>();
                }

                SerializedObject so = new SerializedObject(spatialAudio);
                so.FindProperty("drivetrainClip").objectReferenceValue = drivetrainClip;
                so.FindProperty("tireScrubClip").objectReferenceValue = tireScrubClip;
                so.FindProperty("audioMixer").objectReferenceValue = projectMixer;
                so.FindProperty("machineSfxMixerGroup").objectReferenceValue = machineSfxGroup;
                so.FindProperty("machineSfxGroupName").stringValue = MachineSfxGroupName;
                so.FindProperty("minDistance").floatValue = 0.35f;
                so.FindProperty("maxDistance").floatValue = 6.5f;
                so.FindProperty("useCustomRolloff").boolValue = true;
                so.FindProperty("topSpeedMetersPerSec").floatValue = 1.45f;
                so.FindProperty("teleportSpeedClampMetersPerSec").floatValue = 4.0f;
                so.FindProperty("idleSpeedThreshold").floatValue = 0.03f;
                so.FindProperty("effectiveSoundSpeed").floatValue = 18.0f;
                so.FindProperty("dopplerIntensity").floatValue = 1.0f;
                so.FindProperty("minDopplerFactor").floatValue = 0.72f;
                so.FindProperty("maxDopplerFactor").floatValue = 1.38f;
                so.FindProperty("drivetrainMinVolume").floatValue = 0.18f;
                so.FindProperty("drivetrainMaxVolume").floatValue = 0.85f;
                so.FindProperty("drivetrainMinPitch").floatValue = 0.68f;
                so.FindProperty("drivetrainMaxPitch").floatValue = 1.48f;
                so.FindProperty("cornerLoadPitchDip").floatValue = 0.06f;
                so.FindProperty("scrubYawReferenceDegPerSec").floatValue = 180.0f;
                so.FindProperty("scrubMinSpeedReference").floatValue = 0.4f;
                so.FindProperty("tireStraightVolumeWeight").floatValue = 0.28f;
                so.FindProperty("tireScrubVolumeWeight").floatValue = 0.55f;
                so.FindProperty("tireMinPitch").floatValue = 0.80f;
                so.FindProperty("tireMaxPitch").floatValue = 1.30f;
                so.ApplyModifiedPropertiesWithoutUndo();

                // Verify AFTER state: NetworkObject and all existing components remain in exact original order
                if (netObj != null)
                {
                    int afterNetBehaviourCount = netObj.NetworkedBehaviours != null ? netObj.NetworkedBehaviours.Length : 0;
                    if (netObj.SortKey != beforeSortKey ||
                        (uint)netObj.Flags != beforeFlags ||
                        afterNetBehaviourCount != beforeNetBehaviourCount)
                    {
                        throw new InvalidOperationException(
                            $"NetworkObject state changed unexpectedly on '{prefabPath}'! Aborting save.");
                    }
                }

                Component[] afterComponents = prefabRoot.GetComponents<Component>();
                for (int i = 0; i < beforeTypesExcludingAudio.Count; i++)
                {
                    if (i >= afterComponents.Length || afterComponents[i] == null || afterComponents[i].GetType() != beforeTypesExcludingAudio[i])
                    {
                        throw new InvalidOperationException(
                            $"Component order shifted at index {i} on '{prefabPath}'! Aborting save.");
                    }
                }

                PrefabUtility.SaveAsPrefabAsset(prefabRoot, prefabPath);
                Debug.Log(
                    $"[RCCarAudioGenerator] Wired RCCarSpatialAudio onto '{prefabPath}' " +
                    $"(NetworkObject SortKey={beforeSortKey}, NetworkedBehaviours={beforeNetBehaviourCount} untouched).");
            }
            finally
            {
                PrefabUtility.UnloadPrefabContents(prefabRoot);
            }
        }

        private static void ResolveProjectMachineSfxMixer(out AudioMixer mixer, out AudioMixerGroup machineSfxGroup)
        {
            mixer = null;
            machineSfxGroup = null;

            string[] mixerGuids = AssetDatabase.FindAssets("t:AudioMixer");
            for (int i = 0; i < mixerGuids.Length; i++)
            {
                string path = AssetDatabase.GUIDToAssetPath(mixerGuids[i]);
                AudioMixer candidate = AssetDatabase.LoadAssetAtPath<AudioMixer>(path);
                if (candidate == null) continue;

                AudioMixerGroup[] matches = candidate.FindMatchingGroups(MachineSfxGroupName);
                if (matches != null && matches.Length > 0)
                {
                    mixer = candidate;
                    machineSfxGroup = matches[0];
                    return;
                }
            }
        }

        public static void RunVerificationSelfTest()
        {
            // 1. Verify Doppler math: 1.4 m/s RC car passing trackside camera -> ~14.4% pitch drop
            Vector3 carPos = new Vector3(0f, 0f, 0f);
            Vector3 listenerAhead = new Vector3(0f, 0f, 1.0f);
            Vector3 listenerBehind = new Vector3(0f, 0f, -1.0f);
            Vector3 carVel = new Vector3(0f, 0f, 1.4f);

            float approachDoppler = RCCarSpatialAudio.ComputeDopplerFactor(carVel, carPos, listenerAhead);
            float recedeDoppler = RCCarSpatialAudio.ComputeDopplerFactor(carVel, carPos, listenerBehind);
            float pitchDropPct = (1.0f - (recedeDoppler / approachDoppler)) * 100.0f;

            if (approachDoppler <= 1.05f || recedeDoppler >= 0.95f || pitchDropPct < 12.0f || pitchDropPct > 18.0f)
            {
                throw new InvalidOperationException(
                    $"SelfTest Doppler math out of range: approach={approachDoppler:F4}, recede={recedeDoppler:F4}, drop={pitchDropPct:F2}%.");
            }

            // 2. Verify custom rolloff curve values at close fly-by (0.15m) vs far arena (4.0m) vs maxDistance (6.5m)
            AnimationCurve rolloff = RCCarSpatialAudio.BuildCustomRolloffCurve(0.35f, 6.5f);
            float gainClose = rolloff.Evaluate(0.15f / 6.5f);
            float gainFar = rolloff.Evaluate(4.0f / 6.5f);
            float gainMax = rolloff.Evaluate(1.0f);

            if (gainClose < 0.98f || gainFar < 0.15f || gainFar > 0.35f || gainMax < 0.05f || gainMax > 0.12f)
            {
                throw new InvalidOperationException(
                    $"SelfTest CustomRolloff gain out of range: close={gainClose:F3}, far={gainFar:F3}, max={gainMax:F3}.");
            }

            // 3. Verify all three car prefabs have RCCarSpatialAudio with both generated clips assigned and zero missing scripts
            foreach (string prefabPath in VehiclePrefabPaths)
            {
                GameObject asset = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath);
                if (asset == null)
                {
                    throw new InvalidOperationException($"SelfTest: Failed to load prefab '{prefabPath}'.");
                }

                RCCarSpatialAudio comp = asset.GetComponent<RCCarSpatialAudio>();
                if (comp == null || comp.DrivetrainClip == null || comp.TireScrubClip == null)
                {
                    throw new InvalidOperationException($"SelfTest: Prefab '{prefabPath}' missing RCCarSpatialAudio or assigned AudioClips.");
                }

                Component[] allComps = asset.GetComponentsInChildren<Component>(true);
                for (int i = 0; i < allComps.Length; i++)
                {
                    if (allComps[i] == null)
                    {
                        throw new InvalidOperationException($"SelfTest: Prefab '{prefabPath}' contains a missing script reference.");
                    }
                }
            }

            // 4. Verify nested BakedVehiclePool instances in RaceTrackShell.prefab inherit RCCarSpatialAudio
            GameObject trackShell = AssetDatabase.LoadAssetAtPath<GameObject>("Assets/Prefabs/Track/RaceTrackShell.prefab");
            if (trackShell != null)
            {
                RCCarSpatialAudio[] pooledAudios = trackShell.GetComponentsInChildren<RCCarSpatialAudio>(true);
                if (pooledAudios.Length < 3)
                {
                    throw new InvalidOperationException(
                        $"SelfTest: Expected >= 3 pooled vehicles with RCCarSpatialAudio in RaceTrackShell.prefab, found {pooledAudios.Length}.");
                }
                Debug.Log($"[RCCarAudioGenerator] SelfTest verified {pooledAudios.Length} pooled cars in RaceTrackShell.prefab inherited RCCarSpatialAudio cleanly.");
            }

            Debug.Log(
                $"[RCCarAudioGenerator] SelfTest PASSED | Doppler 1.4m/s fly-by: approach={approachDoppler:F4}x -> recede={recedeDoppler:F4}x " +
                $"({pitchDropPct:F1}% drop) | Rolloff: 0.15m={gainClose:F2}, 4.0m={gainFar:F2}, 6.5m={gainMax:F2}.");
        }
    }
}
