// Transcribes the filters of the Dodo and Apap render modes from the original files they were taken from into the
// plain files the player reads (see legacy/src/AdmBw64Player.Core/FilterFiles.cs): dodo.json, apap.json and the WAVE
// files of Apap's impulse responses, then loads them back as the player does.
//   dotnet run --project legacy/tools/FilterExport -c Release -- [dodo tables] [apap folder] [output folder]
// The defaults are local/dodo/tables, local/apap and local/filters of this checkout.
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AdmBw64Player;
using AdmBw64Player.Apap;
using AdmBw64Player.Dodo;
using AdmBw64Player.FilterExport;

string local = AppContext.BaseDirectory;
while (!Directory.Exists(Path.Combine(local, "local"))) {
    local = Path.GetDirectoryName(local) ?? throw new DirectoryNotFoundException("No local folder above this program.");
}
local = Path.Combine(local, "local");
string dodoTables = args.Length > 0 ? args[0] : Path.Combine(local, "dodo", "tables");
string apapFolder = args.Length > 1 ? args[1] : Path.Combine(local, "apap");
string output = args.Length > 2 ? args[2] : Path.Combine(local, "filters");
Directory.CreateDirectory(output);

DodoFile dodo = DodoSources.Read(dodoTables);
WriteJson(Path.Combine(output, DodoData.FileName), dodo);
DodoData.Load(output);
Console.WriteLine($"{DodoData.FileName}: from {dodoTables}");

const string headName = "apap-head.wav", earlyName = "apap-early.wav", lateName = "apap-late.wav";
ApapSources.Filters apap = ApapSources.Read(apapFolder, headName, earlyName, lateName);
WriteJson(Path.Combine(output, ApapData.FileName), apap.File);
WriteWave(Path.Combine(output, headName), apap.Head, apap.File.SampleRate);
WriteWave(Path.Combine(output, earlyName), apap.Early, apap.File.SampleRate);
WriteWave(Path.Combine(output, lateName), apap.Late, apap.File.SampleRate);
ApapData.Load(output);
Console.WriteLine($"{ApapData.FileName}, {headName}, {earlyName}, {lateName}: from {apapFolder}");

// Indented, except that an array of numbers, or of short arrays of numbers, stays on one line
static void WriteJson<T>(string path, T contents) {
    StringBuilder text = new();
    Write(JsonSerializer.SerializeToNode(contents, FilterFiles.Json), 0);
    text.Append('\n');
    File.WriteAllText(path, text.ToString());

    void Write(JsonNode? node, int depth) {
        string indent = new(' ', 2 * depth + 2);
        switch (node) {
            case JsonObject properties:
                text.Append("{\n");
                int left = properties.Count;
                foreach ((string name, JsonNode? value) in properties) {
                    text.Append(indent).Append(JsonSerializer.Serialize(name)).Append(": ");
                    Write(value, depth + 1);
                    text.Append(--left > 0 ? ",\n" : "\n");
                }
                text.Append(' ', 2 * depth).Append('}');
                break;
            case JsonArray items when items.All(item => item is JsonValue || item is JsonArray { Count: <= 3 } small && small.All(value => value is JsonValue)):
                text.Append('[').AppendJoin(", ", items.Select(item => item!.ToJsonString().Replace(",", ", "))).Append(']');
                break;
            case JsonArray items:
                text.Append("[\n");
                for (int i = 0; i < items.Count; i++) {
                    text.Append(indent);
                    Write(items[i], depth + 1);
                    text.Append(i + 1 < items.Count ? ",\n" : "\n");
                }
                text.Append(' ', 2 * depth).Append(']');
                break;
            default:
                text.Append(node?.ToJsonString() ?? "null");
                break;
        }
    }
}

// 32-bit float samples, the channels interleaved
static void WriteWave(string path, float[][] channels, int sampleRate) {
    int frames = channels[0].Length, blockAlign = channels.Length * sizeof(float);
    using BinaryWriter writer = new(File.Create(path));
    writer.Write("RIFF"u8);
    writer.Write(4 + 8 + 16 + 8 + frames * blockAlign);
    writer.Write("WAVE"u8);
    writer.Write("fmt "u8);
    writer.Write(16);
    writer.Write((short)3);
    writer.Write((short)channels.Length);
    writer.Write(sampleRate);
    writer.Write(sampleRate * blockAlign);
    writer.Write((short)blockAlign);
    writer.Write((short)32);
    writer.Write("data"u8);
    writer.Write(frames * blockAlign);
    for (int frame = 0; frame < frames; frame++) {
        foreach (float[] channel in channels) {
            writer.Write(channel[frame]);
        }
    }
}
