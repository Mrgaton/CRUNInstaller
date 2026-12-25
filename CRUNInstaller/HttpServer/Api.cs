using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace CRUNInstaller.HttpServer
{
    internal static partial class Api
    {
        [DllImport("user32")] private static extern bool SetProcessDPIAware();

        private static readonly Dictionary<string, Func<Arguments, Task<object>>> routes = new Dictionary<string, Func<Arguments, Task<object>>>(StringComparer.OrdinalIgnoreCase);

        static Api()
        {
            SetProcessDPIAware();

            MapFiles();
            MapProcesses();
            MapNetwork();
            MapSystem();
            MapDesktop();
        }

        private static void Map(string route, Func<Arguments, object> handler) => routes.Add("/" + route, args => Task.FromResult(handler(args)));

        private static void MapAsync(string route, Func<Arguments, Task<object>> handler) => routes.Add("/" + route, handler);

        public static bool Has(string route) => routes.ContainsKey(route);

        public static async Task<string> Invoke(string route, Stream body)
        {
            string json;

            using (var reader = new StreamReader(body, Encoding.UTF8))
                json = await reader.ReadToEndAsync();

            return ToJson(await routes[route](Arguments.Parse(json)));
        }

        public static string ToJson(object value) => new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Serialize(value);

        private static Task<object> OnStaThread(Func<object> action)
        {
            var result = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                try { result.SetResult(action()); }
                catch (Exception ex) { result.SetException(ex); }
            })
            { IsBackground = true };

            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();

            return result.Task;
        }
    }

    internal sealed class Arguments
    {
        private readonly IDictionary<string, object> values;

        private Arguments(IDictionary<string, object> values) => this.values = values;

        public static Arguments Parse(string json) => new Arguments(string.IsNullOrWhiteSpace(json)
            ? new Dictionary<string, object>()
            : new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Deserialize<Dictionary<string, object>>(json));

        public bool Has(string name) => values.TryGetValue(name, out var value) && value != null;

        public string Text(string name, string fallback = null) => Has(name) ? Convert.ToString(values[name], CultureInfo.InvariantCulture) : fallback;

        public string Require(string name) => Text(name) ?? throw new ArgumentException("Missing argument: " + name);

        public string FilePath(string name) => Environment.ExpandEnvironmentVariables(Require(name));

        public int Number(string name, int fallback = 0) => Has(name) ? Convert.ToInt32(values[name], CultureInfo.InvariantCulture) : fallback;

        public long Long(string name, long fallback = 0) => Has(name) ? Convert.ToInt64(values[name], CultureInfo.InvariantCulture) : fallback;

        public bool Flag(string name, bool fallback = false) => Has(name) ? Convert.ToBoolean(values[name], CultureInfo.InvariantCulture) : fallback;

        public string[] List(string name)
        {
            if (!Has(name)) return [];
            if (values[name] is string single) return [single];

            return ((IEnumerable)values[name]).Cast<object>().Select(item => Convert.ToString(item, CultureInfo.InvariantCulture)).ToArray();
        }

        public Dictionary<string, string> Pairs(string name) => Has(name)
            ? ((IDictionary<string, object>)values[name]).ToDictionary(pair => pair.Key, pair => Convert.ToString(pair.Value, CultureInfo.InvariantCulture))
            : new Dictionary<string, string>();
    }
}
