using System;
using System.Collections;
using System.IO;
using UnityEngine;
using UnityEngine.Networking;
#if UNITY_STANDALONE_WIN || UNITY_WSA || UNITY_EDITOR_WIN
using UnityEngine.Windows.Speech;
#endif
using ByYourSight.Audio;
using ByYourSight.Perception;

namespace ByYourSight.InputSystem.Nlu
{
    /// <summary>
    /// Free-speech capture for the NLU path:
    ///   trigger (wake phrase "Hello Sight" / push-to-talk key / StartListening())
    ///   -> microphone recording with energy-based end-of-speech detection
    ///   -> WAV upload to Tools/SpeechServer (Whisper, Bahasa Indonesia)
    ///   -> transcript delivered to <see cref="TranscriptReady"/>.
    ///
    /// While recording, all KeywordRecognizers are paused (PhraseRecognitionSystem.Shutdown) so
    /// a free sentence such as "tolong cari botol" is not ALSO executed by the rigid keyword path,
    /// and the microphone is not shared between two recognizers.
    /// </summary>
    public class SpeechCaptureClient : MonoBehaviour
    {
        public enum CaptureState { Idle, Listening, Uploading }

        [Header("ASR Server (Tools/SpeechServer/asr_server.py)")]
        [Tooltip("Leave empty to derive it from RealWorldObjectDetector.serverUrl (same laptop) + asrPort.")]
        public string serverUrlOverride = "";
        public int asrPort = 8766;
        [Range(2f, 30f)] public float requestTimeoutSeconds = 10f;

        [Header("Triggers")]
        [Tooltip("Spoken through the existing Windows keyword recognizer to start free speech.")]
        public string[] wakePhrases = { "hello sight", "halo sight", "hey sight" };
        [Tooltip("Editor / Remoting keyboard push-to-talk.")]
        public KeyCode pushToTalkKey = KeyCode.V;

        [Header("Microphone")]
        [Tooltip("Empty = system default microphone.")]
        public string microphoneDevice = "";
        public int sampleRate = 16000;

        [Header("End-of-speech detection")]
        [Tooltip("Ignore the start of the recording (our own 'listening' earcon).")]
        [Range(0f, 1f)] public float ignoreFirstSeconds = 0.25f;
        [Tooltip("Give up if the user does not start speaking within this time.")]
        [Range(1f, 10f)] public float noSpeechTimeoutSeconds = 4f;
        [Tooltip("Stop after this much silence once speech has started.")]
        [Range(0.3f, 2f)] public float endSilenceSeconds = 0.8f;
        [Range(2f, 15f)] public float maxUtteranceSeconds = 7f;
        [Tooltip("Absolute minimum RMS treated as speech.")]
        [Range(0.001f, 0.1f)] public float minSpeechRms = 0.012f;
        [Tooltip("Speech must be this many times louder than the measured noise floor.")]
        [Range(1.5f, 6f)] public float speechToNoiseRatio = 3f;

        [Header("Status (read-only)")]
        [SerializeField] private CaptureState _state = CaptureState.Idle;
        [SerializeField] private string _lastTranscript = "";
        [SerializeField] private float _lastAsrLatencyMs;

        public CaptureState State => _state;
        public bool IsBusy => _state != CaptureState.Idle;
        public string LastTranscript => _lastTranscript;
        public float LastAsrLatencyMs => _lastAsrLatencyMs;

        /// <summary>Raised on the main thread with the recognized text (may be empty).</summary>
        public event Action<string> TranscriptReady;
        /// <summary>Raised when capture/upload fails; argument is a spoken Indonesian message.</summary>
        public event Action<string> CaptureFailed;

        private AudioClip _micClip;
        private Coroutine _captureRoutine;
#if UNITY_STANDALONE_WIN || UNITY_WSA || UNITY_EDITOR_WIN
        private KeywordRecognizer _wakeRecognizer;
        private volatile bool _wakeRequested;
#endif

        [Serializable]
        private class AsrResponse
        {
            public string text;
            public float latency_ms;
            public string error;
        }

        private void Start()
        {
            if (Microphone.devices.Length == 0)
                Debug.LogWarning("[NLU/ASR] No microphone found. Free-speech commands are disabled.");
            else
                Debug.Log("[NLU/ASR] Microphones: " + string.Join(", ", Microphone.devices) + " | ASR server: " + GetServerUrl());

#if UNITY_STANDALONE_WIN || UNITY_WSA || UNITY_EDITOR_WIN
            if (wakePhrases != null && wakePhrases.Length > 0)
            {
                try
                {
                    _wakeRecognizer = new KeywordRecognizer(wakePhrases, ConfidenceLevel.Medium);
                    _wakeRecognizer.OnPhraseRecognized += args => _wakeRequested = true;
                    _wakeRecognizer.Start();
                }
                catch (Exception e)
                {
                    Debug.LogWarning("[NLU/ASR] Wake phrase recognizer unavailable: " + e.Message);
                }
            }
#endif
        }

        private void Update()
        {
#if UNITY_STANDALONE_WIN || UNITY_WSA || UNITY_EDITOR_WIN
            if (_wakeRequested)
            {
                _wakeRequested = false;
                StartListening();
            }
#endif
            if (pushToTalkKey != KeyCode.None && Input.GetKeyDown(pushToTalkKey))
                StartListening();
        }

        private void OnDestroy()
        {
            StopMicrophone();
            ResumeKeywordRecognition();
#if UNITY_STANDALONE_WIN || UNITY_WSA || UNITY_EDITOR_WIN
            if (_wakeRecognizer != null)
            {
                if (_wakeRecognizer.IsRunning) _wakeRecognizer.Stop();
                _wakeRecognizer.Dispose();
            }
#endif
        }

        /// <summary>Starts one free-speech capture. Ignored if a capture is already running.</summary>
        public bool StartListening(float delaySeconds = 0f)
        {
            if (IsBusy || !isActiveAndEnabled)
                return false;
            if (Microphone.devices.Length == 0)
            {
                CaptureFailed?.Invoke("Mikrofon tidak ditemukan");
                return false;
            }
            _captureRoutine = StartCoroutine(CaptureRoutine(delaySeconds));
            return true;
        }

        /// <summary>Aborts the current capture/upload without delivering a transcript.</summary>
        public void CancelListening()
        {
            if (_captureRoutine != null) StopCoroutine(_captureRoutine);
            _captureRoutine = null;
            StopMicrophone();
            ResumeKeywordRecognition();
            _state = CaptureState.Idle;
        }

        public string GetServerUrl()
        {
            if (!string.IsNullOrWhiteSpace(serverUrlOverride))
                return serverUrlOverride.Trim();

            string host = "127.0.0.1";
            RealWorldObjectDetector det = FindObjectOfType<RealWorldObjectDetector>();
            if (det != null && Uri.TryCreate(det.serverUrl, UriKind.Absolute, out Uri u))
                host = u.Host;
            return $"http://{host}:{asrPort}/transcribe";
        }

        // =====================================================================================

        private IEnumerator CaptureRoutine(float delaySeconds)
        {
            _state = CaptureState.Listening;

            if (delaySeconds > 0f)
                yield return new WaitForSeconds(delaySeconds);

            PauseKeywordRecognition();

            // The user wants to talk: stop our own speech so the mic does not record the TTS.
            PriorityAudioManager pam = PriorityAudioManager.Instance;
            if (pam != null)
            {
                pam.StopCurrentSpeech();
                pam.PlayEarcon(EarconType.ListeningStart);
            }

            string device = string.IsNullOrWhiteSpace(microphoneDevice) ? null : microphoneDevice;
            int clipSeconds = Mathf.CeilToInt(maxUtteranceSeconds + noSpeechTimeoutSeconds + 1f);
            _micClip = Microphone.Start(device, false, clipSeconds, sampleRate);
            if (_micClip == null)
            {
                Fail("Mikrofon tidak bisa dipakai");
                yield break;
            }

            // Wait for the microphone to actually start delivering samples.
            float waitStart = Time.realtimeSinceStartup;
            while (Microphone.GetPosition(device) <= 0)
            {
                if (Time.realtimeSinceStartup - waitStart > 1.5f)
                {
                    Fail("Mikrofon tidak merespons");
                    yield break;
                }
                yield return null;
            }

            int fs = _micClip.frequency;
            int frame = Mathf.Max(1, fs / 50); // 20 ms
            float[] buf = new float[frame];
            int readPos = 0;
            int ignoreSamples = Mathf.RoundToInt(ignoreFirstSeconds * fs);
            float noiseFloor = -1f;
            int loudFrames = 0;
            int speechStartSample = -1;
            int lastVoiceSample = -1;
            float t0 = Time.realtimeSinceStartup;

            while (true)
            {
                int pos = Microphone.GetPosition(device);
                bool recording = Microphone.IsRecording(device);

                while (readPos + frame <= pos)
                {
                    _micClip.GetData(buf, readPos);
                    float rms = Rms(buf);

                    if (readPos >= ignoreSamples)
                    {
                        // Track the noise floor from frames that are not speech.
                        if (noiseFloor < 0f) noiseFloor = rms;
                        else if (speechStartSample < 0) noiseFloor = Mathf.Lerp(noiseFloor, rms, 0.05f);

                        float threshold = Mathf.Max(minSpeechRms, noiseFloor * speechToNoiseRatio);
                        if (rms > threshold)
                        {
                            loudFrames++;
                            lastVoiceSample = readPos + frame;
                            if (speechStartSample < 0 && loudFrames >= 3)
                                speechStartSample = Mathf.Max(0, readPos - 3 * frame);
                        }
                        else
                        {
                            loudFrames = 0;
                        }
                    }
                    readPos += frame;
                }

                float elapsed = Time.realtimeSinceStartup - t0;
                if (speechStartSample < 0 && elapsed > noSpeechTimeoutSeconds + ignoreFirstSeconds)
                {
                    StopMicrophone();
                    ResumeKeywordRecognition();
                    if (pam != null) pam.PlayEarcon(EarconType.ListeningEnd);
                    _state = CaptureState.Idle;
                    TranscriptReady?.Invoke(""); // nothing said
                    yield break;
                }

                bool silenceAfterSpeech = speechStartSample >= 0 && lastVoiceSample >= 0 &&
                                          (readPos - lastVoiceSample) > endSilenceSeconds * fs;
                bool tooLong = speechStartSample >= 0 && (readPos - speechStartSample) > maxUtteranceSeconds * fs;
                if (silenceAfterSpeech || tooLong || !recording)
                    break;

                yield return null;
            }

            int endSample = Mathf.Min(readPos, _micClip.samples);
            int startSample = Mathf.Max(0, speechStartSample - Mathf.RoundToInt(0.3f * fs));
            int length = Mathf.Max(0, endSample - startSample);
            float[] samples = new float[length * _micClip.channels];
            if (length > 0) _micClip.GetData(samples, startSample);
            int channels = _micClip.channels;

            StopMicrophone();
            ResumeKeywordRecognition();
            if (pam != null) pam.PlayEarcon(EarconType.ListeningEnd);

            if (length < fs / 5)
            {
                _state = CaptureState.Idle;
                TranscriptReady?.Invoke("");
                yield break;
            }

            // ---- Upload -----------------------------------------------------------------
            _state = CaptureState.Uploading;
            byte[] wav = EncodeWav16(samples, channels, fs);
            string url = GetServerUrl();
            float sent = Time.realtimeSinceStartup;

            using (UnityWebRequest req = new UnityWebRequest(url, UnityWebRequest.kHttpVerbPOST))
            {
                req.uploadHandler = new UploadHandlerRaw(wav) { contentType = "audio/wav" };
                req.downloadHandler = new DownloadHandlerBuffer();
                req.timeout = Mathf.CeilToInt(requestTimeoutSeconds);
                yield return req.SendWebRequest();

                if (req.result != UnityWebRequest.Result.Success)
                {
                    Debug.LogWarning($"[NLU/ASR] Request to {url} failed: {req.error}");
                    Fail("Server pengenal suara tidak tersambung");
                    yield break;
                }

                AsrResponse resp = null;
                try { resp = JsonUtility.FromJson<AsrResponse>(req.downloadHandler.text); }
                catch (Exception e) { Debug.LogWarning("[NLU/ASR] Bad response: " + e.Message); }

                if (resp == null || !string.IsNullOrEmpty(resp.error))
                {
                    Fail("Suara tidak bisa diproses");
                    yield break;
                }

                _lastTranscript = (resp.text ?? "").Trim();
                _lastAsrLatencyMs = resp.latency_ms;
                Debug.Log($"[NLU/ASR] \"{_lastTranscript}\" (audio {length / (float)fs:0.0}s, ASR {resp.latency_ms:0} ms, round-trip {(Time.realtimeSinceStartup - sent) * 1000f:0} ms)");
            }

            _state = CaptureState.Idle;
            _captureRoutine = null;
            TranscriptReady?.Invoke(_lastTranscript);
        }

        private void Fail(string spokenMessage)
        {
            StopMicrophone();
            ResumeKeywordRecognition();
            _state = CaptureState.Idle;
            _captureRoutine = null;
            CaptureFailed?.Invoke(spokenMessage);
        }

        private void StopMicrophone()
        {
            string device = string.IsNullOrWhiteSpace(microphoneDevice) ? null : microphoneDevice;
            if (Microphone.IsRecording(device))
                Microphone.End(device);
            if (_micClip != null)
            {
                Destroy(_micClip);
                _micClip = null;
            }
        }

        private static void PauseKeywordRecognition()
        {
#if UNITY_STANDALONE_WIN || UNITY_WSA || UNITY_EDITOR_WIN
            try
            {
                if (PhraseRecognitionSystem.Status == SpeechSystemStatus.Running)
                    PhraseRecognitionSystem.Shutdown();
            }
            catch (Exception e) { Debug.LogWarning("[NLU/ASR] Could not pause keywords: " + e.Message); }
#endif
        }

        private static void ResumeKeywordRecognition()
        {
#if UNITY_STANDALONE_WIN || UNITY_WSA || UNITY_EDITOR_WIN
            try
            {
                if (PhraseRecognitionSystem.Status != SpeechSystemStatus.Running)
                    PhraseRecognitionSystem.Restart();
            }
            catch (Exception e) { Debug.LogWarning("[NLU/ASR] Could not resume keywords: " + e.Message); }
#endif
        }

        private static float Rms(float[] buf)
        {
            double sum = 0;
            for (int i = 0; i < buf.Length; i++) sum += buf[i] * buf[i];
            return (float)Math.Sqrt(sum / buf.Length);
        }

        /// <summary>16-bit PCM WAV (what Whisper/soundfile read without extra codecs).</summary>
        public static byte[] EncodeWav16(float[] samples, int channels, int sampleRate)
        {
            using (MemoryStream ms = new MemoryStream(44 + samples.Length * 2))
            using (BinaryWriter w = new BinaryWriter(ms))
            {
                int dataBytes = samples.Length * 2;
                w.Write(new[] { 'R', 'I', 'F', 'F' });
                w.Write(36 + dataBytes);
                w.Write(new[] { 'W', 'A', 'V', 'E' });
                w.Write(new[] { 'f', 'm', 't', ' ' });
                w.Write(16);
                w.Write((short)1);                       // PCM
                w.Write((short)channels);
                w.Write(sampleRate);
                w.Write(sampleRate * channels * 2);      // byte rate
                w.Write((short)(channels * 2));          // block align
                w.Write((short)16);                      // bits per sample
                w.Write(new[] { 'd', 'a', 't', 'a' });
                w.Write(dataBytes);
                for (int i = 0; i < samples.Length; i++)
                    w.Write((short)Mathf.Clamp(Mathf.RoundToInt(samples[i] * 32767f), short.MinValue, short.MaxValue));
                w.Flush();
                return ms.ToArray();
            }
        }
    }
}
