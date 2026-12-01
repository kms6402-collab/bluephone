using System.Web.Script.Serialization;

namespace BluePhone
{
    // Windows 창 프로그램용 JSON: 함께 쓰는 Channel.cs · Server.cs 가 찾는 Store.Json (파란전화기 본체와 같은 JavaScriptSerializer)
    static class Store
    {
        public static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
    }
}
