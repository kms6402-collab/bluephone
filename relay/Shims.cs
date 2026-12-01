using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace BluePhone
{
    using Packet = Dictionary<string, object>;

    // 파란전화기와 함께 쓰는 src/Channel.cs 가 찾는 이름들 (Store.Json · NetService) 을 중계 서버용으로 가볍게 구현

    static class Store
    {
        public static readonly JsonShim Json = new JsonShim();
    }

    /// <summary>JavaScriptSerializer 와 같은 모양: 객체 → Dictionary, 배열 → List, 정수 → int/long</summary>
    sealed class JsonShim
    {
        public string Serialize(object o) => JsonSerializer.Serialize(o);

        public T Deserialize<T>(string s) where T : class
        {
            using var doc = JsonDocument.Parse(s);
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

    static class NetService
    {
        public const string AppTag = "bluephone";
        public static string Str(Packet p, string k) => p != null && p.TryGetValue(k, out var v) && v != null ? System.Convert.ToString(v) : null;
        public static bool Bool(Packet p, string k) => p != null && p.TryGetValue(k, out var v) && v is bool b && b;
    }
}
