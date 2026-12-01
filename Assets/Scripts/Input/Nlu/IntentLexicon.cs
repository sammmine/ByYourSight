using System;
using System.Collections.Generic;

namespace ByYourSight.InputSystem.Nlu
{
    /// <summary>
    /// Vocabulary for <see cref="IntentParser"/>. Kept separate from the parsing logic so that
    /// phrases collected from participants can be added without touching the algorithm.
    /// All entries are written in plain lowercase; they are normalized at load time
    /// (filler words inside triggers are removed automatically, "di mana" -> "dimana").
    /// </summary>
    public static class IntentLexicon
    {
        // ---- Normalization ---------------------------------------------------------------

        /// <summary>Single-token spelling variants / slang (applied before matching).</summary>
        public static readonly Dictionary<string, string> TokenRewrites = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            { "gimana", "bagaimana" }, { "gmn", "bagaimana" },
            { "dmn", "dimana" }, { "mana2", "mana" },
            { "aja", "saja" }, { "ajah", "saja" }, { "sajah", "saja" },
            { "apaan", "apa" }, { "apakah", "apa" },
            { "nggak", "tidak" }, { "gak", "tidak" }, { "ga", "tidak" }, { "enggak", "tidak" }, { "ndak", "tidak" }, { "tak", "tidak" },
            { "iya", "ya" }, { "yaa", "ya" }, { "yup", "ya" }, { "yoi", "ya" },
            { "oke", "ok" }, { "okay", "ok" }, { "okey", "ok" },
            { "hp", "handphone" }, { "hape", "handphone" }, { "ponsel", "handphone" }, { "smartphone", "handphone" },
            { "carikan", "cari" }, { "carilah", "cari" }, { "mencari", "cari" }, { "nyari", "cari" }, { "dicari", "cari" }, { "cariin", "cari" },
            { "temukan", "temukan" }, { "nemuin", "temukan" }, { "menemukan", "temukan" },
            { "antarkan", "antar" }, { "antarin", "antar" }, { "anterin", "antar" }, { "anter", "antar" }, { "mengantar", "antar" },
            { "simpankan", "simpan" }, { "simpenin", "simpan" }, { "simpen", "simpan" }, { "menyimpan", "simpan" },
            { "tandain", "tandai" }, { "menandai", "tandai" },
            { "ulang", "ulangi" }, { "ulangin", "ulangi" }, { "mengulang", "ulangi" },
            { "berhentilah", "berhenti" }, { "stopp", "stop" },
            { "diamlah", "diam" }, { "diem", "diam" },
            { "batalkan", "batal" }, { "batalin", "batal" },
            { "hapuskan", "hapus" }, { "hapusin", "hapus" }, { "menghapus", "hapus" },
            { "tunjukkan", "tunjukkan" }, { "tunjukin", "tunjukkan" }, { "tunjukan", "tunjukkan" },
            { "jelasin", "jelaskan" }, { "terangkan", "jelaskan" },
            { "sekeliling", "sekitar" }, { "disekitar", "sekitar" },
            { "didepan", "depan" },
        };

        /// <summary>Multi-word rewrites applied on the joined, space-padded string.</summary>
        public static readonly string[][] PhraseRewrites =
        {
            new[] { " di mana ", " dimana " },
            new[] { " ke mana ", " kemana " },
            new[] { " tidak usah ", " tidak " },
            new[] { " ga usah ", " tidak " },
            new[] { " ada di mana ", " dimana " },
            new[] { " where s ", " where is " },
            new[] { " whats ", " what is " },
            new[] { " hand phone ", " handphone " },
        };

        /// <summary>Politeness, pronouns and particles that carry no intent.</summary>
        public static readonly HashSet<string> Fillers = new HashSet<string>(StringComparer.Ordinal)
        {
            "tolong", "coba", "mohon", "minta", "please", "pls", "dong", "deh", "sih", "nih", "tuh", "kok", "lah", "kah",
            "ya", "yah", "ok", "hai", "halo", "hallo", "hey", "hei", "eh", "em", "emm", "hmm", "um", "uh",
            "saya", "aku", "gue", "gua", "kamu", "anda", "kau", "bisa", "bisakah", "dapatkah",
            "mau", "ingin", "pengen", "pingin", "hendak", "perlu", "butuh", "sedang", "di",
            "me", "my", "i", "you", "can", "could", "would", "the", "a", "an", "want", "to",
            "sight", "byyoursight",
        };

        /// <summary>Words that look like "...ku/...mu/...nya" but must not be cut.</summary>
        public static readonly HashSet<string> KnownWordsEndingInSuffix = new HashSet<string>(StringComparer.Ordinal)
        {
            "buku", "saku", "kaku", "laku", "paku", "suku", "sepatu", "ragu", "rindu", "minggu", "bambu", "kuku", "debu",
            "jamu", "ilmu", "tamu", "temu", "rumu", "madu", "palu", "pilu", "kelambu", "biru", "kelabu", "menu", "sesuatu",
            "lemari", "itu", "satu", "batu", "pintu", "waktu", "ruangmu", "punya", "tanya", "bertanya", "hanya", "semuanya",
            "kanu", "ruang", "tunggu", "lampu", "abu", "baju", "kaku",
        };

        /// <summary>Words before a trigger that negate it ("jangan antar", "tidak mau cari").</summary>
        public static readonly HashSet<string> Negations = new HashSet<string>(StringComparer.Ordinal)
        {
            "jangan", "tidak", "bukan", "batal", "dont", "not", "never",
        };

        /// <summary>A slot is whatever follows these ("simpan ini sebagai dapur").</summary>
        public static readonly HashSet<string> SlotNamingWords = new HashSet<string>(StringComparer.Ordinal)
        {
            "sebagai", "namanya", "bernama", "dinamai", "as", "named",
        };

        /// <summary>Removed from the start of a slot ("cari [ke] [arah] pintu", "simpan [ini] [sebagai] kunci").</summary>
        public static readonly HashSet<string> SlotLeadingNoise = new HashSet<string>(StringComparer.Ordinal)
        {
            "ke", "kearah", "arah", "menuju", "sebagai", "jadi", "dengan", "nama", "namanya", "label", "objek", "benda", "barang",
            "ini", "itu", "yang", "si", "sang", "dimana", "letak", "posisi", "lokasi", "for", "to", "the", "as", "object", "item", "where", "is", "are",
        };

        /// <summary>Removed from the end of a slot ("botol [saya] [di mana] [sekarang]").</summary>
        public static readonly HashSet<string> SlotTrailingNoise = new HashSet<string>(StringComparer.Ordinal)
        {
            "dimana", "mana", "ada", "sekarang", "tadi", "itu", "ini", "sini", "situ", "sana", "berada", "diletakkan", "taruh", "ditaruh", "kemana",
            "dong", "ya", "now", "is", "are",
        };

        // ---- Intent triggers -------------------------------------------------------------

        public static readonly string[] IdentifyTriggers =
        {
            "ini apa", "apa ini", "itu apa", "apa itu", "ini benda apa", "benda apa ini", "barang apa ini", "ini barang apa",
            "objek apa ini", "apa yang depan", "depan apa", "apa yang ada depan", "yang depan apa", "depan ada apa", "ada apa depan",
            "kenali ini", "identifikasi", "benda apa", "barang apa", "apa nama benda", "nama benda", "nama barang",
            "lihat ini", "what is this", "what is that", "identify", "what am i looking at",
        };

        public static readonly string[] DescribeTriggers =
        {
            "ada apa saja", "ada apa", "apa saja", "apa saja yang ada", "lihat sekitar", "sekitar ada apa", "ada apa sekitar",
            "benda apa saja", "objek apa saja", "barang apa saja", "apa yang kamu lihat", "kamu lihat apa", "lihat apa saja",
            "jelaskan sekitar", "gambarkan sekitar", "deskripsikan sekitar", "keadaan sekitar", "sekitar",
            "what is around", "what is there", "what do you see", "look around", "describe",
        };

        public static readonly string[] FindTriggers =
        {
            "cari", "temukan", "dimana", "letak", "posisi", "lokasi", "tunjukkan", "hilang", "ketinggalan",
            "berapa jarak", "seberapa jauh", "jarak ke", "where is", "find", "locate", "how far",
        };

        public static readonly string[] NavigateTriggers =
        {
            "antar ke", "antar", "bawa ke", "bawa", "pergi ke", "jalan ke", "navigasi ke", "navigasi", "arahkan ke", "arahkan",
            "tunjukkan jalan ke", "tunjukkan jalan", "pandu ke", "pandu", "menuju", "kemana", "take me to", "navigate to", "go to", "guide me to",
        };

        /// <summary>Navigation phrased only as "(saya mau) ke [tujuan]"; matches only at utterance start.</summary>
        public static readonly string[] NavigateStartOnlyTriggers = { "ke" };

        /// <summary>"ada kursi kosong nggak?" -> find; matches only at utterance start.</summary>
        public static readonly string[] FindStartOnlyTriggers = { "ada" };

        public static readonly string[] SaveTriggers =
        {
            "simpan", "tandai", "ingat", "catat", "save", "remember", "mark",
        };

        public static readonly string[] RepeatTriggers =
        {
            "ulangi", "sekali lagi", "apa tadi", "tadi apa", "tadi bilang apa", "kurang jelas", "tidak dengar", "tidak jelas",
            "bilang lagi", "repeat", "say again", "again",
        };

        public static readonly string[] DetailTriggers =
        {
            "detail", "details", "lebih lengkap", "lebih rinci", "rinci", "jelaskan", "jelaskan lebih", "lebih jelas", "info lengkap", "more info",
        };

        public static readonly string[] MuteTriggers =
        {
            "diam", "hening", "bisukan", "berhenti bicara", "berhenti ngomong", "jangan bicara", "jangan ngomong", "jangan berisik",
            "matikan suara", "senyap", "mute", "quiet", "be quiet", "silence", "shut up",
        };

        public static readonly string[] UnmuteTriggers =
        {
            "lanjut", "lanjutkan", "bicara lagi", "ngomong lagi", "nyalakan suara", "hidupkan suara", "aktifkan suara", "suara aktif",
            "unmute", "resume", "speak",
        };

        public static readonly string[] CancelTriggers =
        {
            "batal", "berhenti", "stop", "cukup", "selesai", "hentikan", "berhenti navigasi", "batal navigasi", "tidak jadi",
            "cancel", "enough",
        };

        public static readonly string[] HelpTriggers =
        {
            "bantuan", "bantu", "perintah apa saja", "daftar perintah", "cara pakai", "help",
        };

        public static readonly string[] ListSavedTriggers =
        {
            "daftar simpanan", "daftar tersimpan", "apa saja yang tersimpan", "apa saja yang disimpan", "yang disimpan apa saja",
            "yang tersimpan apa saja", "benda tersimpan", "list saved", "saved items",
        };

        public static readonly string[] ClearSavedTriggers =
        {
            "hapus simpanan", "hapus semua", "hapus semua simpanan", "hapus semua tanda", "reset simpanan", "clear saved", "delete saved",
        };

        public static readonly string[] ConfirmTriggers = { "ya", "benar", "betul", "ok", "boleh", "setuju", "lanjutkan", "yes", "yeah", "correct" };
        public static readonly string[] DenyTriggers = { "tidak", "bukan", "jangan", "salah", "no", "nope" };

        // ---- Object / destination vocabulary --------------------------------------------

        /// <summary>
        /// Spoken term -> canonical Indonesian label. Canonical values match the labels that
        /// RealWorldObjectDetector.ToIndonesianLabel produces, so "cari [canonical]" works with
        /// the existing FindObjectByName. Saved labels and destination names are added at runtime.
        /// </summary>
        public static readonly Dictionary<string, string> ObjectSynonyms = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            { "botol", "botol minum" }, { "botol minum", "botol minum" }, { "botol air", "botol minum" }, { "tumbler", "botol minum" },
            { "termos", "botol minum" }, { "bottle", "botol minum" }, { "water bottle", "botol minum" },
            { "gelas", "gelas" }, { "glass", "gelas" }, { "cup", "gelas" },
            { "cangkir", "cangkir" }, { "mug", "cangkir" }, { "mok", "cangkir" }, { "coffee mug", "cangkir" },
            { "handphone", "handphone" }, { "telepon", "handphone" }, { "telpon", "handphone" }, { "phone", "handphone" }, { "cell phone", "handphone" },
            { "meja", "meja" }, { "table", "meja" }, { "desk", "meja" }, { "meja kerja", "meja kerja" },
            { "kursi", "kursi" }, { "bangku", "kursi" }, { "chair", "kursi" },
            { "sofa", "sofa" }, { "couch", "sofa" },
            { "tempat tidur", "tempat tidur" }, { "kasur", "tempat tidur" }, { "ranjang", "tempat tidur" }, { "bed", "tempat tidur" },
            { "tas", "tas" }, { "ransel", "tas" }, { "koper", "tas" }, { "bag", "tas" }, { "backpack", "tas" },
            { "televisi", "televisi" }, { "tv", "televisi" }, { "teve", "televisi" }, { "tivi", "televisi" }, { "monitor", "televisi" }, { "layar", "televisi" },
            { "tanaman", "tanaman" }, { "pot", "tanaman" }, { "bunga", "tanaman" }, { "plant", "tanaman" },
            { "kunci", "kunci" }, { "keys", "kunci" }, { "key", "kunci" },
            { "buku", "buku" }, { "book", "buku" },
            { "laptop", "laptop" }, { "komputer", "laptop" }, { "notebook", "laptop" },
            { "pintu", "pintu" }, { "door", "pintu" }, { "pintu keluar", "pintu" }, { "keluar", "pintu" }, { "keluar ruangan", "pintu" },
            { "exit", "pintu" },
            { "rak", "rak" }, { "lemari", "rak" }, { "shelf", "rak" },
            { "tempat sampah", "tempat sampah" }, { "tong sampah", "tempat sampah" }, { "sampah", "tempat sampah" }, { "trash bin", "tempat sampah" },
            { "orang", "orang" }, { "person", "orang" },
            { "jam", "jam" }, { "clock", "jam" },
            { "remote", "remote" }, { "remot", "remote" },
            { "gunting", "gunting" }, { "scissors", "gunting" },
            { "kacamata", "kacamata" }, { "dompet", "dompet" }, { "obat", "obat" }, { "payung", "payung" }, { "sepatu", "sepatu" },
            { "mouse", "mouse" }, { "keyboard", "keyboard" },
        };
    }
}
