"""
By Your Sight - Indonesian speech-to-text server for free-speech (NLU) commands.

Runs next to Tools/ObjectDetectionServer on the same laptop. Unity
(Assets/Scripts/Input/Nlu/SpeechCaptureClient.cs) records one utterance, POSTs it as a
16-bit PCM WAV, and gets the Indonesian transcript back. Intent parsing happens in Unity
(IntentParser.cs), so this server only does ASR.

Usage:
    pip install -r requirements.txt
    python asr_server.py                       # auto: 'small' on GPU, 'base' on CPU; port 8766
    python asr_server.py --model small         # force a model
    python asr_server.py --device cpu --compute-type int8
    python asr_server.py --benchmark sample.wav  # measure latency on this laptop, then exit

Endpoints (http://0.0.0.0:8766):
    POST /transcribe   body: audio/wav  -> {"text": "...", "latency_ms": 812.3, "audio_s": 1.9}
    GET  /health       -> {"ok": true, "model": "small", "device": "cuda"}
"""

import argparse
import io
import json
import threading
import time
import wave
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

import os


def _expose_pip_cuda_dlls():
    """
    Windows: make cuBLAS/cuDNN from the pip wheels (nvidia-cublas-cu12, nvidia-cudnn-cu12,
    see requirements-gpu.txt) visible to ctranslate2, so no system CUDA install or manual
    PATH editing is needed. Must run before ctranslate2 is imported.
    """
    if os.name != "nt":
        return
    import site
    roots = list(site.getsitepackages()) + [site.getusersitepackages()]
    found = []
    for root in roots:
        nv = os.path.join(root, "nvidia")
        if not os.path.isdir(nv):
            continue
        for pkg in os.listdir(nv):
            b = os.path.join(nv, pkg, "bin")
            if os.path.isdir(b):
                found.append(b)
    for b in found:
        os.environ["PATH"] = b + os.pathsep + os.environ.get("PATH", "")
        try:
            os.add_dll_directory(b)
        except (AttributeError, OSError):
            pass
    if found:
        print("[asr] CUDA DLLs from pip: " + ", ".join(os.path.basename(os.path.dirname(b)) for b in found))


_expose_pip_cuda_dlls()

import numpy as np  # noqa: E402
from faster_whisper import WhisperModel  # noqa: E402

# Biases Whisper towards the app's vocabulary (command words and object names).
DEFAULT_PROMPT = (
    "Perintah suara bahasa Indonesia untuk asisten tunanetra. "
    "Ini apa? Ada apa saja? Cari botol minum. Di mana kunci saya? Antar ke pintu. "
    "Simpan objek. Ulangi. Detail. Diam. Lanjut. Batal. Bantuan. "
    "gelas, cangkir, handphone, kursi, meja, tas, laptop, buku, televisi, tempat sampah, rak, kacamata, dompet."
)

MAX_BODY_BYTES = 16000 * 2 * 30  # 30 s of 16 kHz mono PCM16


def read_wav(data: bytes) -> np.ndarray:
    """PCM16 WAV bytes -> float32 mono 16 kHz array (what faster-whisper expects)."""
    with wave.open(io.BytesIO(data), "rb") as w:
        channels = w.getnchannels()
        width = w.getsampwidth()
        rate = w.getframerate()
        frames = w.readframes(w.getnframes())
    if width != 2:
        raise ValueError(f"expected 16-bit PCM, got {width * 8}-bit")
    audio = np.frombuffer(frames, dtype="<i2").astype(np.float32) / 32768.0
    if channels > 1:
        audio = audio.reshape(-1, channels).mean(axis=1)
    if rate != 16000:
        # Simple linear resampling is enough for speech recognition.
        n_out = int(round(len(audio) * 16000 / rate))
        audio = np.interp(np.linspace(0, len(audio) - 1, n_out), np.arange(len(audio)), audio).astype(np.float32)
    return audio


class Transcriber:
    def __init__(self, args):
        self.args = args
        device = args.device
        compute = args.compute_type
        if device == "auto":
            try:
                import ctranslate2
                device = "cuda" if ctranslate2.get_cuda_device_count() > 0 else "cpu"
            except Exception:
                device = "cpu"
        if compute == "auto":
            compute = "int8_float16" if device == "cuda" else "int8"
        self.lock = threading.Lock()
        t = time.time()
        try:
            self._load(device, compute)
        except Exception as e:
            # Typical on laptops: CUDA runtime DLLs (cublas/cudnn) missing, or the GPU is
            # already full because YOLO runs on it. These errors only appear at the first
            # inference, so the warm-up inside _load() is what detects them.
            if device != "cuda":
                raise
            print(f"[asr] GPU unusable ({e}); falling back to CPU int8")
            self._load("cpu", "int8")
        print(f"[asr] Model '{self.model_name}' ready on {self.device} ({self.compute}) in {time.time() - t:.1f}s")

    def _load(self, device, compute):
        # "auto": 'small' is accurate and fast enough on a GPU; on a laptop CPU it takes ~5.6 s
        # per 3 s command, so 'base' (~2 s, same transcripts in our tests) is used instead.
        name = self.args.model
        if name == "auto":
            name = "small" if device == "cuda" else "base"
        print(f"[asr] Loading faster-whisper '{name}' on {device} ({compute}) ...")
        self.model = WhisperModel(name, device=device, compute_type=compute,
                                  cpu_threads=self.args.cpu_threads)
        self.device, self.compute, self.model_name = device, compute, name
        # Warm-up must reach the encoder (VAD off, non-silent input), otherwise missing CUDA
        # DLLs would only surface on the first real request.
        noise = (np.random.default_rng(0).standard_normal(16000) * 0.05).astype(np.float32)
        self.transcribe(noise, vad=False)

    def transcribe(self, audio: np.ndarray, vad: bool = True) -> str:
        with self.lock:
            segments, _info = self.model.transcribe(
                audio,
                language=self.args.language,
                beam_size=self.args.beam_size,
                vad_filter=vad,
                vad_parameters={"min_silence_duration_ms": 300},
                initial_prompt=self.args.prompt,
                condition_on_previous_text=False,
                without_timestamps=True,
                temperature=0.0,
            )
            return " ".join(s.text.strip() for s in segments).strip()


def make_handler(tr: Transcriber):
    class Handler(BaseHTTPRequestHandler):
        def _json(self, code, obj):
            body = json.dumps(obj).encode("utf-8")
            self.send_response(code)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)

        def do_GET(self):
            if self.path.startswith("/health"):
                self._json(200, {"ok": True, "model": tr.model_name, "device": tr.device})
            else:
                self._json(404, {"error": "not found"})

        def do_POST(self):
            if not self.path.startswith("/transcribe"):
                self._json(404, {"error": "not found"})
                return
            length = int(self.headers.get("Content-Length", "0"))
            if length <= 44 or length > MAX_BODY_BYTES:
                self._json(400, {"error": f"invalid body size {length}"})
                return
            try:
                audio = read_wav(self.rfile.read(length))
                t = time.perf_counter()
                text = tr.transcribe(audio)
                ms = (time.perf_counter() - t) * 1000
                print(f"[asr] {len(audio) / 16000:.1f}s audio -> {ms:.0f} ms: \"{text}\"")
                self._json(200, {"text": text, "latency_ms": ms, "audio_s": len(audio) / 16000})
            except Exception as e:
                print(f"[asr] error: {e}")
                self._json(500, {"error": str(e)})

        def log_message(self, fmt, *a):  # keep the console readable
            pass

    return Handler


def main():
    ap = argparse.ArgumentParser(description="Indonesian Whisper ASR server for By Your Sight")
    ap.add_argument("--model", default="auto", help="auto (small on GPU, base on CPU) | tiny | base | small | medium | path")
    ap.add_argument("--device", default="auto", help="auto | cuda | cpu")
    ap.add_argument("--compute-type", default="auto", help="auto | int8 | int8_float16 | float16 | float32")
    ap.add_argument("--cpu-threads", type=int, default=0, help="0 = library default")
    ap.add_argument("--language", default="id")
    ap.add_argument("--beam-size", type=int, default=1, help="1 = fastest; 5 = slightly more accurate")
    ap.add_argument("--prompt", default=DEFAULT_PROMPT, help="vocabulary bias text ('' to disable)")
    ap.add_argument("--port", type=int, default=8766)
    ap.add_argument("--benchmark", metavar="WAV", help="transcribe this file 5x, print latency, exit")
    args = ap.parse_args()

    tr = Transcriber(args)

    if args.benchmark:
        with open(args.benchmark, "rb") as f:
            audio = read_wav(f.read())
        times = []
        for i in range(5):
            t = time.perf_counter()
            text = tr.transcribe(audio)
            times.append((time.perf_counter() - t) * 1000)
            print(f"  run {i + 1}: {times[-1]:.0f} ms  \"{text}\"")
        print(f"[bench] {len(audio) / 16000:.1f}s audio, median {sorted(times)[2]:.0f} ms on {tr.device}")
        return

    server = ThreadingHTTPServer(("0.0.0.0", args.port), make_handler(tr))
    print(f"[asr] Ready on 0.0.0.0:{args.port}  (POST /transcribe, GET /health)  Ctrl+C to stop")
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        pass


if __name__ == "__main__":
    main()
