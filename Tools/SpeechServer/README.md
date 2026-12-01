# Speech Server (Whisper ASR) untuk perintah bicara bebas (NLU)

Server ini mengubah suara pengguna menjadi teks bahasa Indonesia. Pemahaman maksud (NLU)
dilakukan di Unity (`Assets/Scripts/Input/Nlu/IntentParser.cs`). Server ini berjalan
**terpisah** dari `Tools/ObjectDetectionServer` (port 8766 vs 8765) di laptop yang sama.

```
Mikrofon ─► SpeechCaptureClient (Unity) ─WAV─► asr_server.py (Whisper) ─teks─► IntentParser ─► ProcessVoiceCommand
```

## Menjalankan

```bash
cd Tools/SpeechServer
python -m venv .venv
.venv\Scripts\activate          # Windows
pip install -r requirements.txt
python asr_server.py            # pertama kali mengunduh model (~140 MB 'base' / ~480 MB 'small')
```

Server otomatis memilih model `small` jika GPU (CUDA) bisa dipakai, dan `base` jika berjalan di CPU.
Cek: `http://127.0.0.1:8766/health`.

Mengukur kecepatan di laptop sendiri:

```bash
python asr_server.py --benchmark contoh.wav
```

### Hasil ukur (laptop pengembang, CPU, GPU MX450 belum aktif)

| Model | Rata-rata per perintah (~3 dtk audio) | Transkrip 6 kalimat uji |
|---|---|---|
| tiny  | ~1,0 dtk | 2 salah ("jarikan", "objek jantuh") |
| base  | ~2,0 dtk | 6/6 benar |
| small | ~5,6 dtk | 6/6 benar |

Kalimat uji dibuat dengan TTS Google (suara bersih). Perlu diuji ulang dengan suara asli
partisipan melalui mikrofon HoloLens.

### Memakai GPU (opsional)

`ctranslate2` membutuhkan CUDA 12 cuBLAS + cuDNN 9. Tanpa itu server tetap jalan di CPU
(muncul pesan `GPU unusable ... falling back to CPU`). Untuk GPU NVIDIA cukup:

```bash
pip install -r requirements.txt -r requirements-gpu.txt
```

Tidak perlu instal CUDA Toolkit atau mengubah `PATH`: `asr_server.py` otomatis memakai DLL
dari paket pip tersebut (log: `[asr] CUDA DLLs from pip: cublas, cudnn`). Yang dibutuhkan
hanya driver NVIDIA yang cukup baru (cek dengan `nvidia-smi`, kolom *CUDA Version* ≥ 12).

## Cara memakai di aplikasi

- Ucapkan **"Hello Sight"**, tekan **V** (Editor/Remoting), atau klik **Mic** di panel
  "NLU — Bicara Bebas" (kanan bawah). Setelah bunyi *listening*, ucapkan perintah bebas,
  misalnya *"tolong carikan botol minum saya"* atau *"kunci saya di mana ya"*.
- Perintah singkat lama (*Ini apa*, *Diam*, *Batal*, …) tetap berjalan seperti biasa dan
  tetap paling cepat.
- Kolom **Uji** di panel yang sama menguji NLU dengan kalimat ketikan tanpa mikrofon/server.
- Untuk build UWP (HoloLens tanpa Remoting), isi `serverUrl` di `RealWorldObjectDetector`
  dengan IP laptop; alamat server suara diturunkan dari situ (port 8766).

## Menguji NLU tanpa Unity

```bash
dotnet run --project Tools/NluTests                       # semua kalimat di test_utterances.tsv
dotnet run --project Tools/NluTests -- "botolku di mana"  # kalimat bebas
```

Tambahkan kalimat asli dari partisipan ke `Tools/NluTests/test_utterances.tsv` untuk evaluasi.
