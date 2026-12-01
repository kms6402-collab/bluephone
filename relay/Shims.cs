using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace BluePhone
{
    using Packet = Dictionary<string, object>;

    // 콘솔판(.NET 8)용 JSON: 함께 쓰는 Channel.cs · Server.cs 가 찾는 Store.Json 을 System.Text.Json 으로 구현
    // (Windows 창 프로그램은 win/Shims.cs 에서 JavaScriptSerializer 로 같은 이름을 구현)

    static class Store
    {
        public static readonly JsonShim Json = new JsonShim();
    }

    /// <summary>JavaScriptSerializer 와 같은 모양: 객체 → Dictionary, 배열 → List, 정수 → int/long</summary>
    sealed class JsonShim
    {
        static readonly JsonDocumentOptions Opt = new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };

        public string Serialize(object o) => JsonSerializer.Serialize(o);

        public T Deserialize<T>(string s) where T : class
        {
            using var doc = JsonDocument.Parse(s, Opt);
            return Convert(doc.RootElement) as T;
        }

        static object Convert(JsonElement e)
        {
            switch (e.ValueKind)
            {
                case JsonValueKind.Object:
                    var d = new Packet();
                    foreach (var p in e.EnumerateObject()) d[p.Name] = Convert(p.Value);
                    return d;
                case JsonValueKind.Array:
                    return e.EnumerateArray().Select(Convert).ToList();
                case JsonValueKind.String: return e.GetString();
                case JsonValueKind.Number:
                    if (e.TryGetInt32(out var i)) return i;
                    if (e.TryGetInt64(out var l)) return l;
                    return e.GetDouble();
                case JsonValueKind.True: return true;
                case JsonValueKind.False: return false;
                default: return null;
            }
        }
    }
}
