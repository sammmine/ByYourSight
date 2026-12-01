using System.Collections;
using UnityEngine;
using ByYourSight.Audio;
using ByYourSight.Navigation;
using ByYourSight.Perception;

namespace ByYourSight.InputSystem.Nlu
{
    /// <summary>
    /// Free-speech (NLU) path, running NEXT TO the existing rigid keyword commands:
    ///   SpeechCaptureClient transcript -> IntentParser -> dialog policy -> canonical command
    ///   -> VoiceAndGestureController.ProcessVoiceCommand (unchanged).
    ///
    /// Dialog policy (safety first for blind/low-vision users):
    ///  - high confidence            -> execute immediately
    ///  - medium confidence          -> "Maksud Anda, cari botol minum?" (ya / tidak)
    ///  - low confidence / no intent -> "Maaf, saya tidak mengerti"
    ///  - missing object             -> "Cari apa?" and listen again for the answer
    ///  - destructive (hapus simpanan) is always confirmed
    ///
    /// Attaches itself automatically next to VoiceAndGestureController after the scene loads,
    /// so the scene and existing scripts do not need to be edited.
    /// </summary>
    public class NluVoiceRouter : MonoBehaviour
    {
        [Header("Dialog thresholds")]
        [Range(0f, 1f)] public float executeConfidence = 0.75f;
        [Range(0f, 1f)] public float minConfidence = 0.5f;
        [Tooltip("Seconds a confirmation question stays open.")]
        [Range(3f, 20f)] public float pendingTimeoutSeconds = 10f;
        [Tooltip("Automatically re-open the microphone for the answer after asking a question.")]
        public bool listenForAnswers = true;

        [Header("Editor test panel")]
        public bool showDebugPanel = true;

        [Header("Status (read-only)")]
        [SerializeField] private string _lastTranscript = "";
        [SerializeField] private string _lastResult = "";

        private enum Pending { None, Confirm, SlotForFind, SlotForNavigate, SlotForSave }

        private IntentParser _parser;
        private SpeechCaptureClient _capture;
        private VoiceAndGestureController _controller;
        private ObjectRecognizer _recognizer;
        private SpatialBeaconAndNavigator _navigator;

        private Pending _pending = Pending.None;
        private NluResult _pendingResult;
        private float _pendingSince;
        private string _typedTest = "tolong carikan botol minum saya";

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void AutoAttach()
        {
            VoiceAndGestureController controller = FindObjectOfType<VoiceAndGestureController>();
            if (controller == null)
            {
                Debug.LogWarning("[NLU] VoiceAndGestureController not found; free-speech commands disabled.");
                return;
            }
            if (controller.GetComponent<NluVoiceRouter>() == null)
                controller.gameObject.AddComponent<NluVoiceRouter>();
        }

        private void Awake()
        {
            _parser = new IntentParser();
            _controller = GetComponent<VoiceAndGestureController>();
            _capture = GetComponent<SpeechCaptureClient>();
            if (_capture == null)
                _capture = gameObject.AddComponent<SpeechCaptureClient>();
        }

        private void OnEnable()
        {
            if (_capture != null)
            {
                _capture.TranscriptReady += HandleTranscript;
                _capture.CaptureFailed += HandleCaptureFailed;
            }
        }

        private void OnDisable()
        {
            if (_capture != null)
            {
                _capture.TranscriptReady -= HandleTranscript;
                _capture.CaptureFailed -= HandleCaptureFailed;
            }
        }

        private void Start()
        {
            _recognizer = _controller != null && _controller.objectRecognizer != null
                ? _controller.objectRecognizer : FindObjectOfType<ObjectRecognizer>();
            _navigator = _controller != null && _controller.navigator != null
                ? _controller.navigator : FindObjectOfType<SpatialBeaconAndNavigator>();
        }

        private void Update()
        {
            if (_pending != Pending.None && Time.time - _pendingSince > pendingTimeoutSeconds && !_capture.IsBusy)
                ClearPending();
        }

        // =====================================================================================

        /// <summary>Entry point for any transcript (ASR result or typed test sentence).</summary>
        public void HandleTranscript(string transcript)
        {
            _lastTranscript = transcript ?? "";
            if (string.IsNullOrWhiteSpace(transcript))
            {
                // Nothing was heard. If we were waiting for an answer, close the question quietly.
                if (_pending != Pending.None)
                {
                    ClearPending();
                    Say("Baik, dibatalkan");
                }
                return;
            }

            RefreshVocabulary();

            // 1. Answer to an open question
            if (_pending == Pending.Confirm)
            {
                bool? yes = _parser.ParseYesNo(transcript);
                if (yes.HasValue)
                {
                    NluResult confirmed = _pendingResult;
                    ClearPending();
                    _lastResult = $"Konfirmasi: {(yes.Value ? "YA" : "TIDAK")} -> {confirmed}";
                    if (yes.Value) Execute(confirmed);
                    else Say("Baik, dibatalkan");
                    return;
                }
                ClearPending(); // a new command instead of yes/no
            }
            else if (_pending == Pending.SlotForFind || _pending == Pending.SlotForNavigate || _pending == Pending.SlotForSave)
            {
                Pending slotFor = _pending;
                ClearPending();
                NluResult answer = _parser.Parse(transcript);
                if (answer.Intent == VoiceIntent.Cancel || answer.Intent == VoiceIntent.Deny)
                {
                    Say("Baik, dibatalkan");
                    return;
                }
                // "botol" / "ke pintu" / a full new sentence: take its slot, or the whole answer.
                string slot = !string.IsNullOrEmpty(answer.Slot) ? answer.Slot : IntentParser.Normalize(transcript);
                NluResult filled = new NluResult
                {
                    Transcript = transcript,
                    Intent = slotFor == Pending.SlotForFind ? VoiceIntent.FindObject
                           : slotFor == Pending.SlotForNavigate ? VoiceIntent.NavigateTo
                           : VoiceIntent.SaveObject,
                    Slot = slot,
                    Confidence = 0.9f,
                    MatchedTrigger = "(jawaban)"
                };
                _lastResult = filled.ToString();
                Execute(filled);
                return;
            }

            // 2. New utterance
            NluResult r = _parser.Parse(transcript);
            _lastResult = r.ToString();
            Debug.Log($"[NLU] \"{transcript}\" -> {r} => \"{r.CanonicalCommand}\"");

            if (r.Intent == VoiceIntent.None || r.Confidence < minConfidence)
            {
                NotUnderstood();
                return;
            }

            if (r.Intent == VoiceIntent.Confirm || r.Intent == VoiceIntent.Deny)
            {
                Say("Tidak ada pertanyaan yang perlu dijawab");
                return;
            }

            if (r.MissingSlot)
            {
                switch (r.Intent)
                {
                    case VoiceIntent.FindObject: Ask(Pending.SlotForFind, null, "Cari apa?"); return;
                    case VoiceIntent.NavigateTo: Ask(Pending.SlotForNavigate, null, "Mau diantar ke mana?"); return;
                }
            }

            if (r.Intent == VoiceIntent.ClearSaved)
            {
                Ask(Pending.Confirm, r, "Hapus semua objek tersimpan? Jawab ya atau tidak");
                return;
            }

            if (r.Confidence < executeConfidence)
            {
                Ask(Pending.Confirm, r, $"Maksud Anda, {Describe(r)}?");
                return;
            }

            Execute(r);
        }

        private void Execute(NluResult r)
        {
            if (_controller == null)
            {
                Debug.LogWarning("[NLU] No VoiceAndGestureController to execute: " + r);
                return;
            }

            if (r.Negated)
            {
                bool guiding = _navigator != null && (_navigator.isNavigationActive || _navigator.isBeaconActive);
                if (guiding) _controller.ProcessVoiceCommand("batal");
                else Say("Baik, tidak jadi");
                return;
            }

            string cmd = r.CanonicalCommand;
            if (string.IsNullOrEmpty(cmd))
            {
                NotUnderstood();
                return;
            }

            Debug.Log($"[NLU] Execute \"{cmd}\" (from \"{r.Transcript}\")");
            // fromMicrophone:false -> skip the keyword-path workaround that turns a misheard
            // "cari X" into "ini apa"; Whisper transcripts don't have that failure mode.
            _controller.ProcessVoiceCommand(cmd, fromMicrophone: false);
        }

        private void Ask(Pending kind, NluResult r, string question)
        {
            _pending = kind;
            _pendingResult = r;
            _pendingSince = Time.time;

            PriorityAudioManager pam = PriorityAudioManager.Instance;
            if (pam != null && pam.isMuted) pam.isMuted = false; // same rule as a new keyword query
            Say(question);

            if (listenForAnswers && _capture != null)
                StartCoroutine(ListenAfterSpeech());
        }

        private IEnumerator ListenAfterSpeech()
        {
            // Wait until the question has been spoken so the mic doesn't record our own TTS.
            yield return new WaitForSeconds(0.4f);
            float start = Time.time;
            PriorityAudioManager pam = PriorityAudioManager.Instance;
            while (pam != null && !string.IsNullOrEmpty(pam.currentSpokenText) && Time.time - start < 8f)
                yield return null;

            if (_pending != Pending.None && !_capture.IsBusy)
                _capture.StartListening(0.15f);
        }

        private void HandleCaptureFailed(string spokenMessage)
        {
            PriorityAudioManager pam = PriorityAudioManager.Instance;
            if (pam != null) pam.PlayEarcon(EarconType.Failure);
            Say(spokenMessage + ". Gunakan perintah singkat");
            ClearPending();
        }

        private void NotUnderstood()
        {
            PriorityAudioManager pam = PriorityAudioManager.Instance;
            if (pam != null) pam.PlayEarcon(EarconType.Failure);
            Say("Maaf, saya tidak mengerti. Ucapkan Bantuan untuk contoh perintah");
        }

        private void ClearPending()
        {
            _pending = Pending.None;
            _pendingResult = null;
        }

        private static void Say(string text)
        {
            if (PriorityAudioManager.Instance != null)
                PriorityAudioManager.Instance.EnqueueSpeech(text, AudioPriority.P3_ObjectIdentity);
        }

        /// <summary>Natural spoken description of what will be executed (for confirmations).</summary>
        private static string Describe(NluResult r)
        {
            switch (r.Intent)
            {
                case VoiceIntent.FindObject: return "cari " + r.Slot;
                case VoiceIntent.NavigateTo: return "antar ke " + r.Slot;
                case VoiceIntent.SaveObject: return string.IsNullOrEmpty(r.Slot) ? "simpan objek di depan" : "simpan sebagai " + r.Slot;
                case VoiceIntent.IdentifyObject: return "apa benda di depan Anda";
                case VoiceIntent.DescribeScene: return "benda apa saja di sekitar";
                case VoiceIntent.Repeat: return "ulangi pesan terakhir";
                case VoiceIntent.Detail: return "penjelasan lebih detail";
                case VoiceIntent.Mute: return "diam";
                case VoiceIntent.Unmute: return "aktifkan suara";
                case VoiceIntent.Cancel: return r.Negated ? "batalkan" : "berhenti";
                case VoiceIntent.Help: return "bantuan";
                case VoiceIntent.ListSaved: return "daftar simpanan";
                default: return r.CanonicalCommand;
            }
        }

        /// <summary>Saved labels and destination names become slot vocabulary.</summary>
        private void RefreshVocabulary()
        {
            if (_recognizer != null)
            {
                foreach (string label in _recognizer.GetSavedLabels())
                    _parser.AddVocabulary(label);
            }
            if (_navigator != null && _navigator.destinations != null)
            {
                foreach (NavigationDestination d in _navigator.destinations)
                    if (d != null && !string.IsNullOrWhiteSpace(d.destinationName))
                        _parser.AddVocabulary(d.destinationName);
            }
        }

        // =====================================================================================
        // Editor / Remoting test panel (bottom-right, does not overlap the existing HUD)

        private void OnGUI()
        {
            if (!showDebugPanel) return;

            const float w = 380f, h = 190f;
            GUILayout.BeginArea(new Rect(Screen.width - w - 16, Screen.height - h - 16, w, h), "NLU — Bicara Bebas", GUI.skin.window);

            string state = _capture == null ? "-" :
                _capture.State == SpeechCaptureClient.CaptureState.Listening ? "MENDENGARKAN…" :
                _capture.State == SpeechCaptureClient.CaptureState.Uploading ? "MEMPROSES…" : "siap";
            GUILayout.Label($"Status: {state}   [{(_capture != null ? _capture.pushToTalkKey.ToString() : "-")}] / \"Hello Sight\"" +
                            (_pending != Pending.None ? $"   (menunggu: {_pending})" : ""));
            GUILayout.Label($"Dengar: \"{_lastTranscript}\"" + (_capture != null && _capture.LastAsrLatencyMs > 0 ? $"  ({_capture.LastAsrLatencyMs:0} ms)" : ""));
            GUILayout.Label("NLU: " + _lastResult);

            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Mic", GUILayout.Width(50)) && _capture != null)
                _capture.StartListening();
            _typedTest = GUILayout.TextField(_typedTest);
            if (GUILayout.Button("Uji", GUILayout.Width(50)))
                HandleTranscript(_typedTest);
            GUILayout.EndHorizontal();

            GUILayout.EndArea();
        }
    }
}
