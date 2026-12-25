using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace CRUNInstaller.HttpServer
{
    internal static class DynamicInvoker
    {
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        private static extern IntPtr LoadLibrary(string lpFileName);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Ansi, ExactSpelling = true)]
        private static extern IntPtr GetProcAddress(IntPtr hModule, string lpProcName);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool FreeLibrary(IntPtr hModule);

        private static readonly Dictionary<Type, Func<string, object>> TypeParsers = new Dictionary<Type, Func<string, object>>
        {
            { typeof(IntPtr), literal => new IntPtr(ParseAddress(literal)) },
            { typeof(UIntPtr), literal => new UIntPtr((ulong)ParseAddress(literal)) },
            { typeof(ulong),  literal => ulong.Parse(literal) },
            { typeof(long),   literal => long.Parse(literal) },
            { typeof(uint),   literal => uint.Parse(literal) },
            { typeof(int),    literal => int.Parse(literal) },
            { typeof(ushort), literal => ushort.Parse(literal) },
            { typeof(short),  literal => short.Parse(literal) },
            { typeof(byte),   literal => byte.Parse(literal) },
            { typeof(sbyte),  literal => sbyte.Parse(literal) },
            { typeof(char),   literal => char.Parse(literal) },
            { typeof(bool),   literal => bool.Parse(literal) },
            { typeof(float),  literal => float.Parse(literal, CultureInfo.InvariantCulture) },
            { typeof(double), literal => double.Parse(literal, CultureInfo.InvariantCulture) },
        };

        private static long ParseAddress(string literal) => literal.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? Convert.ToInt64(literal, 16) : long.Parse(literal);

        private static Type ResolveType(string typeName)
        {
            switch (typeName)
            {
                case "BOOL":
                case "LONG": return typeof(int);
                case "ULONG": return typeof(uint);
            }

            return TypeMap.TryGetValue(typeName, out var type) ? type : throw new NotSupportedException($"Type '{typeName}' is not supported.");
        }

        private static CharSet? GetStringCharSet(string typeName, CharSet charSet)
        {
            switch (typeName.ToUpperInvariant())
            {
                case "LPSTR":
                case "LPCSTR": return CharSet.Ansi;
                case "LPWSTR":
                case "LPCWSTR": return CharSet.Unicode;
                case "STRING":
                case "LPTSTR": return charSet;
                default: return null;
            }
        }

        private static IntPtr AllocateString(string literal, CharSet charSet, List<IntPtr> pointers)
        {
            IntPtr ptr;
            switch (charSet)
            {
                case CharSet.Unicode:
                    ptr = Marshal.StringToHGlobalUni(literal);
                    break;
                case CharSet.Ansi:
                    ptr = Marshal.StringToHGlobalAnsi(literal);
                    break;
                case CharSet.Auto:
                default:
                    ptr = Marshal.StringToHGlobalAuto(literal);
                    break;
            }
            if (ptr != IntPtr.Zero) {
                pointers.Add(ptr);
            }
            return ptr;
        }

        public static string InvokeSingle(
            string dllName,
            string methodName,
            string paramList,
            CallingConvention callConv,
            string returnTypeName,
            CharSet charSet = CharSet.Auto)
        {
            Type returnType = ResolveType(returnTypeName);
            var parameters = ParseParameters(paramList);

            var types = new Type[parameters.Count];
            var values = new object[parameters.Count];
            var buffers = new List<(IntPtr Pointer, int Size)>();
            var stringPointersToFree = new List<IntPtr>();

            try
            {
                for (int i = 0; i < parameters.Count; i++)
                {
                    var (typeName, literal) = parameters[i];

                    if (string.Equals(typeName, "buffer", StringComparison.OrdinalIgnoreCase))
                    {
                        int size = int.Parse(literal);
                        IntPtr buffer = Marshal.AllocHGlobal(size);
                        stringPointersToFree.Add(buffer);
                        Marshal.Copy(new byte[size], 0, buffer, size);

                        buffers.Add((buffer, size));
                        types[i] = typeof(IntPtr);
                        values[i] = buffer;
                        continue;
                    }

                    types[i] = ResolveType(typeName);
                    var stringCharSet = GetStringCharSet(typeName, charSet);

                    if (stringCharSet.HasValue)
                    {
                        values[i] = AllocateString(literal, stringCharSet.Value, stringPointersToFree);
                    }
                    else if (TypeParsers.TryGetValue(types[i], out var parser))
                    {
                        try
                        {
                            values[i] = parser(literal);
                        }
                        catch (FormatException ex)
                        {
                            throw new ArgumentException($"Failed to parse value '{literal}' for type '{typeName}'.", ex);
                        }
                        catch (OverflowException ex)
                        {
                            throw new ArgumentException($"Value '{literal}' is out of range for type '{typeName}'.", ex);
                        }
                    }
                    else
                    {
                        throw new NotSupportedException($"Parameter type '{typeName}' is not supported.");
                    }
                }

                IntPtr hLib = LoadLibrary(dllName);

                if (hLib == IntPtr.Zero)
                    throw new DllNotFoundException($"Failed to load DLL '{dllName}'. Error code: {Marshal.GetLastWin32Error()}");

                try
                {
                    IntPtr pfn = GetProcAddress(hLib, methodName);

                    if (pfn == IntPtr.Zero) pfn = GetProcAddress(hLib, methodName + "W");

                    if (pfn == IntPtr.Zero)
                        throw new EntryPointNotFoundException($"Function '{methodName}' not found in '{dllName}'. Error code: {Marshal.GetLastWin32Error()}");

                    var dm = new DynamicMethod(
                        $"__dyn_{Guid.NewGuid():N}",
                        typeof(object),
                        [typeof(object[])],
                        typeof(DynamicInvoker).Module,
                        skipVisibility: true);

                    var il = dm.GetILGenerator();

                    for (int i = 0; i < types.Length; i++)
                    {
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Ldc_I4, i);
                        il.Emit(OpCodes.Ldelem_Ref);
                        EmitUnboxOrCast(il, types[i]);
                    }

                    if (IntPtr.Size == 8)
                        il.Emit(OpCodes.Ldc_I8, pfn.ToInt64());
                    else
                        il.Emit(OpCodes.Ldc_I4, pfn.ToInt32());

                    il.Emit(OpCodes.Conv_I);

                    il.EmitCalli(OpCodes.Calli, callConv, returnType, types);

                    if (returnType == typeof(void))
                    {
                        il.Emit(OpCodes.Ldnull);
                    }
                    else if (returnType.IsValueType)
                    {
                        il.Emit(OpCodes.Box, returnType);
                    }

                    il.Emit(OpCodes.Ret);

                    var invoker = (Func<object[], object>)dm.CreateDelegate(typeof(Func<object[], object>));

                    var result = invoker(values);

                    string formatted = FormatReturnValue(result, returnType, GetStringCharSet(returnTypeName, charSet));

                    if (buffers.Count == 0) return formatted;

                    return Api.ToJson(new
                    {
                        result = formatted,
                        buffers = buffers.Select(buffer =>
                        {
                            var bytes = new byte[buffer.Size];
                            Marshal.Copy(buffer.Pointer, bytes, 0, buffer.Size);
                            return Convert.ToBase64String(bytes);
                        }).ToArray(),
                    });
                }
                finally
                {
                    if (hLib != IntPtr.Zero)
                    {
                        FreeLibrary(hLib);
                    }
                }
            }
            finally
            {
                foreach (IntPtr ptr in stringPointersToFree)
                {
                    Marshal.FreeHGlobal(ptr);
                }
            }
        }

        private static List<(string Type, string Value)> ParseParameters(string paramList)
        {
            string text = paramList?.Trim() ?? string.Empty;

            if (text.StartsWith("[", StringComparison.Ordinal))
            {
                return new JavaScriptSerializer().Deserialize<object[][]>(text)
                    .Select(pair => (Convert.ToString(pair[0]), Convert.ToString(pair[1], CultureInfo.InvariantCulture)))
                    .ToList();
            }

            return text.Split([','], StringSplitOptions.RemoveEmptyEntries).Select(token =>
            {
                var parts = token.Split(['='], 2);
                if (parts.Length != 2 || string.IsNullOrWhiteSpace(parts[0]) || string.IsNullOrWhiteSpace(parts[1]))
                    throw new ArgumentException($"Invalid parameter format: '{token.Trim()}'. Expected 'type=value'.");

                return (parts[0].Trim(), parts[1].Trim());
            }).ToList();
        }

        private static string FormatReturnValue(object? rawReturnValue, Type expectedReturnType, CharSet? stringCharSet)
        {
            if (expectedReturnType == typeof(void))
            {
                return "void";
            }

            if (rawReturnValue == null)
            {
                return "null";
            }

            if (stringCharSet.HasValue && rawReturnValue is IntPtr ptr)
            {
                if (ptr == IntPtr.Zero) return "null";

                try
                {
                    return (stringCharSet == CharSet.Ansi ? Marshal.PtrToStringAnsi(ptr) : Marshal.PtrToStringUni(ptr)) ?? "(empty string)";
                }
                catch (AccessViolationException) { return $"(Access violation reading string from 0x{ptr.ToInt64():X})"; }
                catch (Exception ex) { return $"(Error reading string from 0x{ptr.ToInt64():X}: {ex.GetType().Name})"; }
            }

            if (rawReturnValue is IntPtr ptrValue)
            {
                return $"0x{ptrValue.ToInt64():X}";
            }
            if (rawReturnValue is UIntPtr uptrValue)
            {
                return $"0x{uptrValue.ToUInt64():X}";
            }

            if (rawReturnValue is string strValue)
            {
                return strValue;
            }

            try
            {
                return Convert.ToString(rawReturnValue, CultureInfo.InvariantCulture) ?? "null";
            }
            catch (Exception ex)
            {
                return $"(Error converting {rawReturnValue.GetType().Name} to string: {ex.Message})";
            }
        }

        public static readonly Dictionary<string, Type> TypeMap = InitializeTypeMap();

        private static Dictionary<string, Type> InitializeTypeMap()
        {
            var map = new Dictionary<string, Type>(StringComparer.OrdinalIgnoreCase);

            map.Add("bool", typeof(bool));
            map.Add("byte", typeof(byte));
            map.Add("sbyte", typeof(sbyte));
            map.Add("char", typeof(char));
            map.Add("short", typeof(short));
            map.Add("ushort", typeof(ushort));
            map.Add("int", typeof(int));
            map.Add("uint", typeof(uint));
            map.Add("long", typeof(long));
            map.Add("ulong", typeof(ulong));
            map.Add("float", typeof(float));
            map.Add("double", typeof(double));
            map.Add("void", typeof(void));

            map.Add("IntPtr", typeof(IntPtr));
            map.Add("UIntPtr", typeof(UIntPtr));

            map.Add("string", typeof(IntPtr));
            map.Add("LPStr", typeof(IntPtr));
            map.Add("LPCStr", typeof(IntPtr));
            map.Add("LPWStr", typeof(IntPtr));
            map.Add("LPCWStr", typeof(IntPtr));
            map.Add("LPTStr", typeof(IntPtr));

            map.Add("BOOLEAN", typeof(byte));
            map.Add("DWORD", typeof(uint));
            map.Add("WORD", typeof(ushort));
            map.Add("WCHAR", typeof(char));

            map.Add("HANDLE", typeof(IntPtr));
            map.Add("HWND", typeof(IntPtr));
            map.Add("HMODULE", typeof(IntPtr));
            map.Add("HINSTANCE", typeof(IntPtr));
            map.Add("HICON", typeof(IntPtr));
            map.Add("HCURSOR", typeof(IntPtr));
            map.Add("HBRUSH", typeof(IntPtr));
            map.Add("HBITMAP", typeof(IntPtr));
            map.Add("HDC", typeof(IntPtr));
            map.Add("HGDIOBJ", typeof(IntPtr));
            map.Add("HLOCAL", typeof(IntPtr));
            map.Add("HGLOBAL", typeof(IntPtr));

            return map;
        }

        private static void EmitUnboxOrCast(ILGenerator il, Type type)
        {
            if (type.IsValueType)
            {
                il.Emit(OpCodes.Unbox_Any, type);
            }
            else
            {
                il.Emit(OpCodes.Castclass, type);
            }
        }
    }
}
