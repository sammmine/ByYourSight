// NLU regression / evaluation runner for Assets/Scripts/Input/Nlu (no Unity required).
//   dotnet run --project Tools/NluTests                 -> run test_utterances.tsv
//   dotnet run --project Tools/NluTests -- "cari botol"  -> parse ad-hoc sentences
using System;
using System.Diagnostics;
using System.IO;
using ByYourSight.InputSystem.Nlu;

public static class Program
{
    public static int Main(string[] args)
    {
        var parser = new IntentParser();
        // Simulates labels the user saved earlier (at runtime NluVoiceRouter adds the real ones).
        parser.AddVocabulary("obat jantung");
        parser.AddVocabulary("kunci kamar");

        if (args.Length > 0)
        {
            foreach (string a in args)
            {
                NluResult r = parser.Parse(a);
                Console.WriteLine($"\"{a}\" -> {r}  => \"{r.CanonicalCommand}\"");
            }
            return 0;
        }

        string path = Path.Combine(AppContext.BaseDirectory, "test_utterances.tsv");
        int total = 0, intentOk = 0, slotOk = 0, slotTotal = 0;
        var sw = new Stopwatch();

        foreach (string line in File.ReadAllLines(path))
        {
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith("#")) continue;
            string[] cols = line.Split('\t');
            if (cols.Length < 3) { Console.WriteLine("BAD LINE: " + line); continue; }

            string expIntent = cols[0].Trim(), expSlot = cols[1].Trim(), text = cols[2].Trim();
            sw.Start();
            NluResult r = parser.Parse(text);
            sw.Stop();
            total++;

            bool iOk = r.Intent.ToString() == expIntent;
            bool sOk = expSlot == "*" || string.Equals(r.Slot ?? "", expSlot, StringComparison.Ordinal);
            if (iOk) intentOk++;
            if (iOk && expSlot != "*") { slotTotal++; if (sOk) slotOk++; }

            if (!iOk || !sOk)
                Console.WriteLine($"FAIL  \"{text}\"\n      expected {expIntent} slot=\"{expSlot}\"\n      got      {r}");
        }

        Console.WriteLine();
        Console.WriteLine($"Intent accuracy : {intentOk}/{total} ({100.0 * intentOk / Math.Max(1, total):0.0}%)");
        Console.WriteLine($"Slot accuracy   : {slotOk}/{slotTotal} ({100.0 * slotOk / Math.Max(1, slotTotal):0.0}%)  (on correct intents)");
        Console.WriteLine($"Avg parse time  : {sw.Elapsed.TotalMilliseconds / Math.Max(1, total):0.000} ms");
        return intentOk == total && slotOk == slotTotal ? 0 : 1;
    }
}
