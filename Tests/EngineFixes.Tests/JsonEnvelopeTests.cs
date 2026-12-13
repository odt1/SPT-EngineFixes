using System;
using System.IO;
using System.Text.Json;
using EngineFixes.Core;

internal static class JsonEnvelopeTests
{
    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new Exception("ASSERT FAILED: " + message);
    }

    internal static void TestValidEnvelopesAndAllDataShapes()
    {
        // Standard EFT/SPT object payload
        string objJson = "{\"err\":0,\"errmsg\":null,\"data\":{\"a\":1,\"b\":[true,false,null,\"escaped \\\"quote\\\" and \\\\ slash and \\u0041 { [ ] }\"],\"c\":{\"nested\":-12.34e+5}}}";
        Check(JsonEnvelopeScanner.TryParseSuccessEnvelope(objJson, out JsonEnvelopeResult r), "object envelope parses");
        Check(r.Err == 0 && r.Crc == 0 && r.HasNonNullData, "object envelope fields match");
        string slice = objJson.Substring(r.DataStart, r.DataLength);
        Check(slice == "{\"a\":1,\"b\":[true,false,null,\"escaped \\\"quote\\\" and \\\\ slash and \\u0041 { [ ] }\"],\"c\":{\"nested\":-12.34e+5}}", "exact object slice");

        // Reordered fields + crc + whitespace + array payload
        string arrJson = " \r\n\t { \"crc\" : 4294967295 , \"data\" : [ 1 , 2 , { \"x\" : \"[not a bracket]\" } ] , \"errmsg\" : null , \"err\" : 0 } \n ";
        Check(JsonEnvelopeScanner.TryParseSuccessEnvelope(arrJson, out r), "array + max uint crc + whitespace parses");
        Check(r.Err == 0 && r.Crc == uint.MaxValue && r.HasNonNullData, "crc max uint preserved");
        Check(arrJson.Substring(r.DataStart, r.DataLength) == "[ 1 , 2 , { \"x\" : \"[not a bracket]\" } ]", "exact array slice");

        // Null data
        string nullData = "{\"err\":0,\"errmsg\":null,\"data\":null,\"crc\":42}";
        Check(JsonEnvelopeScanner.TryParseSuccessEnvelope(nullData, out r), "null data parses");
        Check(r.Err == 0 && r.Crc == 42 && !r.HasNonNullData, "null data reports HasNonNullData=false");

        // Absent data
        string noData = "{\"err\":0,\"errmsg\":null}";
        Check(JsonEnvelopeScanner.TryParseSuccessEnvelope(noData, out r), "absent data parses");
        Check(!r.HasNonNullData, "absent data reports HasNonNullData=false");

        // Primitive data shapes: string, bool, number
        string strData = "{\"err\":0,\"data\":\"hello \\\"world\\\"\"}";
        Check(JsonEnvelopeScanner.TryParseSuccessEnvelope(strData, out r) && r.HasNonNullData, "string data parses");
        Check(strData.Substring(r.DataStart, r.DataLength) == "\"hello \\\"world\\\"\"", "string data slice exact");

        string boolData = "{\"err\":0,\"data\":true}";
        Check(JsonEnvelopeScanner.TryParseSuccessEnvelope(boolData, out r) && r.HasNonNullData, "bool data parses");
        Check(boolData.Substring(r.DataStart, r.DataLength) == "true", "bool data slice exact");

        string numData = "{\"err\":0,\"data\":-0.5e-2}";
        Check(JsonEnvelopeScanner.TryParseSuccessEnvelope(numData, out r) && r.HasNonNullData, "number data parses");
        Check(numData.Substring(r.DataStart, r.DataLength) == "-0.5e-2", "number data slice exact");

        // Deep nesting (> 256 stackalloc boundary, <= 1024 cap)
        string deepOpen = new string('[', 300);
        string deepClose = new string(']', 300);
        string deepJson = "{\"err\":0,\"data\":" + deepOpen + "1" + deepClose + "}";
        Check(JsonEnvelopeScanner.TryParseSuccessEnvelope(deepJson, out r) && r.HasNonNullData, "depth 300 transitions cleanly from stackalloc to heap");
        Check(deepJson.Substring(r.DataStart, r.DataLength) == deepOpen + "1" + deepClose, "deep slice exact");
    }

    internal static void TestFailClosedEdgeCases()
    {
        string[] mustReject =
        {
            "",
            "null",
            "[]",
            "{\"err\":201,\"errmsg\":null,\"data\":{}}",            // non-zero err
            "{\"err\":-1,\"errmsg\":null,\"data\":{}}",             // negative err
            "{\"err\":0,\"errmsg\":\"\",\"data\":{}}",              // non-null empty errmsg
            "{\"err\":0,\"errmsg\":\"bad\",\"data\":{}}",           // non-null errmsg
            "{\"err\":0,\"crc\":-1,\"data\":{}}",                   // negative crc
            "{\"err\":0,\"crc\":4294967296,\"data\":{}}",           // uint overflow crc
            "{\"err\":0,\"crc\":null,\"data\":{}}",                 // null crc
            "{\"err\":0,\"extra\":1,\"data\":{}}",                  // unknown top-level field
            "{\"ERR\":0,\"data\":{}}",                              // non-canonical key casing
            "{\"err\":0,\"err\":0,\"data\":{}}",                    // duplicate err
            "{\"err\":0,\"data\":{},\"data\":{}}",                  // duplicate data
            "{\"err\":0,\"data\":{}} trailing",                     // trailing garbage
            "{\"err\":0,\"data\":{]",                               // mismatched container
            "{\"err\":0,\"data\":[{\"a\":1}]}]}",                   // extra closing bracket
            "{\"err\":0,\"data\":\"unterminated}",                  // unterminated string
            "{\"err\":0,\"data\":\"bad\\xescape\"}",                // invalid escape
            "{\"err\":0,\"data\":\"bad\\u123g\"}",                  // invalid unicode escape
            "{\"err\":0,\"data\":\"raw\nnewline\"}",                // unescaped control char
            "{\"err\":0,\"data\":truefalse}",                       // missing delimiter after primitive
            "{\"err\":0,\"data\":[truefalse]}",                     // adjacent primitives inside array
            "{\"err\":0,\"data\":[01]}",                            // leading zero inside array
            "{\"err\":0,\"data\":[1-2]}",                           // adjacent numbers inside array
            "{\"err\":0,\"data\":{:::,,,}}",                        // stray punctuation in object
            "{\"err\":0,\"data\":{\"a\" \"b\"}}",                   // missing colon in object
            "{\"err\":0,\"data\":[1:2]}",                           // colon inside array
            "{\"err\":0,\"data\":{\"a\":1,}}",                      // trailing comma in object
            "{\"err\":0,\"data\":[1,]}",                            // trailing comma in array
            "{\"err\":0,\"data\":{\"a\":}}",                        // missing object value
            "{\"err\":01,\"data\":{}}",                             // leading zero
            "\uFEFF{\"err\":0,\"data\":{}}",                        // leading UTF-8 BOM
            "{\"err\":0,\"data\":" + new string('[', 1025) + new string(']', 1025) + "}", // depth > 1024
        };

        for (int i = 0; i < mustReject.Length; i++)
        {
            Check(!JsonEnvelopeScanner.TryParseSuccessEnvelope(mustReject[i], out _),
                $"case #{i} must fail closed: {mustReject[i].Substring(0, Math.Min(60, mustReject[i].Length))}");
        }
    }

    internal static void TestRealItemsPayloadParityIfPresent()
    {
        string dir = @"C:\Projects\Temp\boot_bench\live_envelopes";
        if (Directory.Exists(dir))
        {
            string[] files = Directory.GetFiles(dir, "*.json");
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);
            int verified = 0;
            foreach (string path in files)
            {
                string raw = File.ReadAllText(path);
                var sw = System.Diagnostics.Stopwatch.StartNew();
                bool ok = JsonEnvelopeScanner.TryParseSuccessEnvelope(raw, out JsonEnvelopeResult r);
                sw.Stop();
                Check(ok, $"live envelope failed JsonEnvelopeScanner: {Path.GetFileName(path)}");
                Check(r.Err == 0 && r.HasNonNullData && r.DataLength > 0, $"live envelope missing data: {Path.GetFileName(path)}");
                string slice = raw.Substring(r.DataStart, r.DataLength);
                using JsonDocument doc = JsonDocument.Parse(slice);
                Check(doc.RootElement.ValueKind == JsonValueKind.Object || doc.RootElement.ValueKind == JsonValueKind.Array,
                    $"live slice valid JSON container: {Path.GetFileName(path)}");
                verified++;
                Console.WriteLine($"       {Path.GetFileName(path)}: len={raw.Length:N0}, slice={slice.Length:N0}, scan={sw.Elapsed.TotalMilliseconds:F2} ms");
            }
            if (verified > 0)
                return;
        }

        string samplePath = @"C:\Projects\Temp\boot_bench\client_items.json";
        if (File.Exists(samplePath))
        {
            string raw = File.ReadAllText(samplePath);
            Check(JsonEnvelopeScanner.TryParseSuccessEnvelope(raw, out JsonEnvelopeResult r), "live 19.5 MB /client/items envelope parses");
            Check(r.Err == 0 && r.HasNonNullData && r.DataLength > 10_000_000, "live /client/items data slice non-empty");
            string slice = raw.Substring(r.DataStart, r.DataLength);
            using JsonDocument doc = JsonDocument.Parse(slice);
            Check(doc.RootElement.ValueKind == JsonValueKind.Object, "live /client/items slice is valid JSON object");
            Console.WriteLine($"       Verified JsonEnvelopeScanner against live {raw.Length:N0}-char /client/items payload (slice={slice.Length:N0} chars)");
        }
    }
}
