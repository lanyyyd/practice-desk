using System.Text.Json;
using Desk;
var folder = args[0];
bool exportQueries = args.Contains("--queries");
using var engine = new OcrEngine("client");
using var cases = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "cases.json")));
int pass = 0, total = 0;
foreach (var c in cases.RootElement.EnumerateArray())
{
    var file = c.GetProperty("file").GetString();
    total++;
    var text = "";
    try
    {
        text = engine.Read(File.ReadAllBytes(Path.Combine(folder, file + ".raw")),
            c.GetProperty("w").GetInt32(), c.GetProperty("h").GetInt32());
        var q = Question.ParseOcr(text, 0);
        if (exportQueries)
        {
            Console.WriteLine(JsonSerializer.Serialize(new { file, question = q }));
            pass++;
            continue;
        }
        if (q.type == c.GetProperty("type").GetString() &&
            q.stem.Replace('?', '？') == c.GetProperty("stem").GetString()!.Replace("（ ）", "____") &&
            q.options.SequenceEqual(c.GetProperty("options").EnumerateArray().Select(x => x.GetString())))
        { pass++; continue; }
        Console.WriteLine(file + " mismatch: " + JsonSerializer.Serialize(q, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
    }
    catch (FormatException e) { Console.WriteLine(file + " " + e.Message); }
    Console.WriteLine(text.Replace('\n', '|'));
}
Console.WriteLine($"Matching questions (standardized blanks and question marks) {pass}/{total}");
return pass == total ? 0 : 1;
