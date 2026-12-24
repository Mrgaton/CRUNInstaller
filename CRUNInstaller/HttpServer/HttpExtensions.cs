using System.Collections.Specialized;
using System.Net;
using System.Text;
using System.Threading.Tasks;

namespace CRUNInstaller.HttpServer
{
    public static class NameValueCollectionExtensions
    {
        public static bool GetBoolean(this NameValueCollection collection, string param, bool defaultValue = default)
        {
            var result = collection[param];

            return ArgsProcessor.ParseBool(result, defaultValue);
        }
    }

    public static class HttpListenerResponseExtensions
    {
        public static Encoding TextEncoding { get; set; } = Encoding.UTF8;

        public static Task Return(this HttpListenerResponse res, string message)
        {
            byte[] data = TextEncoding.GetBytes(message);

            res.ContentType = "text/plain";
            res.ContentEncoding = TextEncoding;
            res.ContentLength64 = data.LongLength;

            return res.OutputStream.WriteAsync(data, 0, data.Length);
        }

        public static void Return(this HttpListenerResponse res)
        {
            res.ContentLength64 = 0;
            res.StatusCode = 204;
        }
    }
}