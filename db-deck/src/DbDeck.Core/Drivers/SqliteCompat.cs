using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Data.Sqlite;

namespace DbDeck.Core.Drivers;

/// <summary>SQLite 扩展规格：路径与可选入口点（对应 dbx <c>SqliteExtensionSpec</c>）。</summary>
internal readonly record struct SqliteExtensionSpec(string Path, string? EntryPoint);

/// <summary>SQLite 连接打开时的兼容处理：扩展解析/加载、SQLCipher 密钥、<c>if</c>/<c>unistr</c> 兼容函数、SQL 归一化。</summary>
internal static class SqliteCompat
{
    private static readonly string[] LibraryCandidates =
    {
        "e_sqlite3", "libe_sqlite3.so", "libe_sqlite3.dylib", "e_sqlite3.dll",
        "sqlite3", "libsqlite3.so", "libsqlite3.dylib", "winsqlite3.dll",
    };

    // SQLitePCLRaw 会在任何 SqliteConnection.Open 时加载底层库，所以此处的动态解析只影响导出表是否可见。
    private static readonly Lazy<NativeExports> Native = new(ResolveNative, LazyThreadSafetyMode.ExecutionAndPublication);

    internal sealed class NativeExports
    {
        public nint Library;
        public InterruptFn? Interrupt;
        public EnableLoadExtensionFn? EnableLoadExtension;
        public LoadExtensionFn? LoadExtension;
        public FreeFn? Free;
        public MallocFn? Malloc;
        public MallocFn? Malloc64;
        public CreateFunctionV2Fn? CreateFunctionV2;
        public ErrStrFn? ErrStr;
        public ValueTypeFn? ValueType;
        public ValueInt64Fn? ValueInt64;
        public ValueDoubleFn? ValueDouble;
        public ValueTextFn? ValueText;
        public ValueBlobFn? ValueBlob;
        public ValueBytesFn? ValueBytes;
        public ResultNullFn? ResultNull;
        public ResultInt64Fn? ResultInt64;
        public ResultDoubleFn? ResultDouble;
        public ResultTextFn? ResultText;
        public ResultBlobFn? ResultBlob;
        public ResultErrorFn? ResultError;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void InterruptFn(nint db);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int EnableLoadExtensionFn(nint db, int onoff);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int LoadExtensionFn(nint db, nint file, nint proc, out nint errmsg);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void FreeFn(nint ptr);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate nint MallocFn(int size);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void SqliteFuncFn(nint context, int argc, nint argv);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int CreateFunctionV2Fn(nint db, nint name, int nArg, int flags, nint appData, SqliteFuncFn? func, SqliteFuncFn? step, nint final, nint destroy);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate nint ErrStrFn(int rc);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int ValueTypeFn(nint value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate long ValueInt64Fn(nint value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate double ValueDoubleFn(nint value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate nint ValueTextFn(nint value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate nint ValueBlobFn(nint value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int ValueBytesFn(nint value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void ResultNullFn(nint context);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void ResultInt64Fn(nint context, long value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void ResultDoubleFn(nint context, double value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void ResultTextFn(nint context, nint text, int length, nint destroy);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void ResultBlobFn(nint context, nint blob, int length, nint destroy);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void ResultErrorFn(nint context, nint message, int length);

    private const int SqliteOk = 0;
    private const int SqliteNull = 5;
    private const int SqliteInteger = 1;
    private const int SqliteFloat = 2;
    private const int SqliteText = 3;
    private const int SqliteBlob = 4;
    private const int SqliteUtf8 = 0x0001;
    private const int SqliteDeterministic = 0x00000800;
    private const int SqliteInnocuous = 0x00200000;
    private static readonly nint SqliteTransient = new(-1);

    private static NativeExports ResolveNative()
    {
        var exports = new NativeExports();
        foreach (string name in LibraryCandidates)
        {
            if (!NativeLibrary.TryLoad(name, typeof(SqliteCompat).Assembly, null, out nint lib)) continue;
            exports.Library = lib;
            if (NativeLibrary.TryGetExport(lib, "sqlite3_interrupt", out nint p)) exports.Interrupt = Marshal.GetDelegateForFunctionPointer<InterruptFn>(p);
            if (NativeLibrary.TryGetExport(lib, "sqlite3_enable_load_extension", out p)) exports.EnableLoadExtension = Marshal.GetDelegateForFunctionPointer<EnableLoadExtensionFn>(p);
            if (NativeLibrary.TryGetExport(lib, "sqlite3_load_extension", out p)) exports.LoadExtension = Marshal.GetDelegateForFunctionPointer<LoadExtensionFn>(p);
            if (NativeLibrary.TryGetExport(lib, "sqlite3_free", out p)) exports.Free = Marshal.GetDelegateForFunctionPointer<FreeFn>(p);
            if (NativeLibrary.TryGetExport(lib, "sqlite3_malloc", out p)) exports.Malloc = Marshal.GetDelegateForFunctionPointer<MallocFn>(p);
            if (NativeLibrary.TryGetExport(lib, "sqlite3_malloc64", out p)) exports.Malloc64 = Marshal.GetDelegateForFunctionPointer<MallocFn>(p);
            if (NativeLibrary.TryGetExport(lib, "sqlite3_create_function_v2", out p)) exports.CreateFunctionV2 = Marshal.GetDelegateForFunctionPointer<CreateFunctionV2Fn>(p);
            if (NativeLibrary.TryGetExport(lib, "sqlite3_errstr", out p)) exports.ErrStr = Marshal.GetDelegateForFunctionPointer<ErrStrFn>(p);
            if (NativeLibrary.TryGetExport(lib, "sqlite3_value_type", out p)) exports.ValueType = Marshal.GetDelegateForFunctionPointer<ValueTypeFn>(p);
            if (NativeLibrary.TryGetExport(lib, "sqlite3_value_int64", out p)) exports.ValueInt64 = Marshal.GetDelegateForFunctionPointer<ValueInt64Fn>(p);
            if (NativeLibrary.TryGetExport(lib, "sqlite3_value_double", out p)) exports.ValueDouble = Marshal.GetDelegateForFunctionPointer<ValueDoubleFn>(p);
            if (NativeLibrary.TryGetExport(lib, "sqlite3_value_text", out p)) exports.ValueText = Marshal.GetDelegateForFunctionPointer<ValueTextFn>(p);
            if (NativeLibrary.TryGetExport(lib, "sqlite3_value_blob", out p)) exports.ValueBlob = Marshal.GetDelegateForFunctionPointer<ValueBlobFn>(p);
            if (NativeLibrary.TryGetExport(lib, "sqlite3_value_bytes", out p)) exports.ValueBytes = Marshal.GetDelegateForFunctionPointer<ValueBytesFn>(p);
            if (NativeLibrary.TryGetExport(lib, "sqlite3_result_null", out p)) exports.ResultNull = Marshal.GetDelegateForFunctionPointer<ResultNullFn>(p);
            if (NativeLibrary.TryGetExport(lib, "sqlite3_result_int64", out p)) exports.ResultInt64 = Marshal.GetDelegateForFunctionPointer<ResultInt64Fn>(p);
            if (NativeLibrary.TryGetExport(lib, "sqlite3_result_double", out p)) exports.ResultDouble = Marshal.GetDelegateForFunctionPointer<ResultDoubleFn>(p);
            if (NativeLibrary.TryGetExport(lib, "sqlite3_result_text", out p)) exports.ResultText = Marshal.GetDelegateForFunctionPointer<ResultTextFn>(p);
            if (NativeLibrary.TryGetExport(lib, "sqlite3_result_blob", out p)) exports.ResultBlob = Marshal.GetDelegateForFunctionPointer<ResultBlobFn>(p);
            if (NativeLibrary.TryGetExport(lib, "sqlite3_result_error", out p)) exports.ResultError = Marshal.GetDelegateForFunctionPointer<ResultErrorFn>(p);
            return exports;
        }
        return exports;
    }

    private static readonly Func<SqliteConnection, nint>? HandleAccessor = CreateHandleAccessor();

    /// <summary>
    /// 取底层 <c>sqlite3*</c>。Microsoft.Data.Sqlite 11 提供公开的 <see cref="SqliteConnection.Handle"/>（SQLitePCL.sqlite3，继承 SafeHandle）；
    /// 旧版本退回到反射私有字段 <c>_handle</c>。
    /// </summary>
    internal static nint GetHandle(SqliteConnection connection)
    {
        if (HandleAccessor is null) return 0;
        try { return HandleAccessor(connection); } catch { return 0; }
    }

    private static Func<SqliteConnection, nint>? CreateHandleAccessor()
    {
        try
        {
            PropertyInfo? property = typeof(SqliteConnection).GetProperty("Handle", BindingFlags.Instance | BindingFlags.Public);
            if (property is not null && typeof(SafeHandle).IsAssignableFrom(property.PropertyType))
                return conn => property.GetValue(conn) is SafeHandle handle ? handle.DangerousGetHandle() : 0;
            FieldInfo? field = typeof(SqliteConnection).GetField("_handle", BindingFlags.Instance | BindingFlags.NonPublic);
            if (field is null) return null;
            return conn => field.GetValue(conn) is SafeHandle handle ? handle.DangerousGetHandle() : 0;
        }
        catch
        {
            return null;
        }
    }

    public static IEnumerable<int> CipherAttempts(bool encrypted, bool createIfMissing)
    {
        if (!encrypted) return new[] { 0 };
        if (createIfMissing) return new[] { 4 };
        return new[] { 4, 3, 2, 1 };
    }

    /// <summary>对应 dbx <c>ensure_sqlite_encryption_available</c>（无 SQLCipher 特性的构建）。</summary>
    public static void EnsureEncryptionAvailable(bool encrypted)
    {
        if (encrypted)
            throw new InvalidOperationException("Encrypted SQLite support is not compiled in this build. Rebuild with the sqlite-sqlcipher or sqlite-multiple-ciphers feature.");
    }

    public static void ApplyCipherKey(SqliteConnection conn, string? cipherKey, int compatibility)
    {
        if (string.IsNullOrEmpty(cipherKey) || compatibility == 0) return;
        try
        {
            Exec(conn, "PRAGMA cipher = 'sqlcipher'");
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"SQLite cipher setup failed: {ex.Message}", ex);
        }
        try
        {
            Exec(conn, $"PRAGMA legacy = {compatibility.ToString(CultureInfo.InvariantCulture)}");
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"SQLCipher compatibility setup failed: {ex.Message}", ex);
        }
        try
        {
            Exec(conn, "PRAGMA key = '" + cipherKey.Replace("'", "''") + "'");
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"SQLite encryption key setup failed: {ex.Message}", ex);
        }
        try
        {
            using SqliteCommand cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT count(*) FROM sqlite_master";
            cmd.ExecuteScalar();
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Encrypted SQLite database unlock failed. Check the password/key and cipher: {ex.Message}", ex);
        }
    }

    public static void ConfigureBusyTimeout(SqliteConnection conn) => Exec(conn, "PRAGMA busy_timeout = 10000");

    internal static void Exec(SqliteConnection conn, string sql)
    {
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    public static List<SqliteExtensionSpec> ParseExtensionSpecs(string? urlParams)
    {
        var specs = new List<SqliteExtensionSpec>();
        string paramsText = (urlParams ?? "").Trim().TrimStart('?');
        foreach (string part in paramsText.Split('&'))
        {
            int eq = part.IndexOf('=');
            string rawKey = eq < 0 ? part : part[..eq];
            string rawValue = eq < 0 ? "" : part[(eq + 1)..];
            string key = SqlitePaths.DecodeUrlParam(rawKey);
            if (key != "sqlite_extension" && key != "sqlite_extensions") continue;
            string decoded = SqlitePaths.DecodeUrlParam(rawValue);
            foreach (string line in decoded.Split('\n'))
            {
                SqliteExtensionSpec? spec = ParseExtensionSpec(line);
                if (spec is not null) specs.Add(spec.Value);
            }
        }
        return specs;
    }

    private static SqliteExtensionSpec? ParseExtensionSpec(string value)
    {
        string trimmed = value.Trim();
        if (trimmed.Length == 0) return null;
        int bar = trimmed.LastIndexOf('|');
        if (bar >= 0)
        {
            string pathPart = trimmed[..bar];
            string entryPart = trimmed[(bar + 1)..];
            if (pathPart.Trim().Length > 0 && entryPart.Trim().Length > 0)
                return new SqliteExtensionSpec(pathPart.Trim(), entryPart.Trim());
        }
        return new SqliteExtensionSpec(trimmed, null);
    }

    public static void LoadExtensions(SqliteConnection conn, IReadOnlyList<SqliteExtensionSpec> extensions)
    {
        if (extensions.Count == 0) return;
        NativeExports native = Native.Value;
        if (native.EnableLoadExtension is null || native.LoadExtension is null)
            throw new InvalidOperationException("SQLite extension loading failed: native extension entry points are unavailable");
        nint db = GetHandle(conn);
        if (db == 0) throw new InvalidOperationException("SQLite extension loading failed: native handle is unavailable");
        if (native.EnableLoadExtension(db, 1) != SqliteOk)
            throw new InvalidOperationException("SQLite extension loading failed: sqlite3_enable_load_extension returned an error");
        try
        {
            foreach (SqliteExtensionSpec extension in extensions)
            {
                nint pathPtr = Utf8String(extension.Path);
                nint entryPtr = extension.EntryPoint is null ? 0 : Utf8String(extension.EntryPoint);
                try
                {
                    nint errmsg = 0;
                    int rc = native.LoadExtension(db, pathPtr, entryPtr, out nint errmsgPtr);
                    errmsg = errmsgPtr;
                    if (rc != SqliteOk)
                    {
                        string message = errmsg != 0 ? PtrToStringAndFree(native, errmsg) : $"sqlite3_load_extension error code {rc}";
                        throw new InvalidOperationException($"SQLite extension load failed ({extension.Path}): {message}");
                    }
                    if (errmsgPtr != 0 && native.Free is not null) native.Free(errmsgPtr);
                }
                finally
                {
                    Marshal.FreeCoTaskMem(pathPtr);
                    if (entryPtr != 0) Marshal.FreeCoTaskMem(entryPtr);
                }
            }
        }
        finally
        {
            try { native.EnableLoadExtension(db, 0); } catch { }
        }
    }

    private static string PtrToStringAndFree(NativeExports native, nint ptr)
    {
        string message = Marshal.PtrToStringUTF8(ptr) ?? "";
        if (native.Free is not null) native.Free(ptr);
        return message;
    }

    private static nint Utf8String(string s)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(s);
        nint ptr = Marshal.AllocCoTaskMem(bytes.Length + 1);
        Marshal.Copy(bytes, 0, ptr, bytes.Length);
        Marshal.WriteByte(ptr, bytes.Length, 0);
        return ptr;
    }

    public static void RegisterCompatFunctions(SqliteConnection conn)
    {
        NativeExports native = Native.Value;
        if (native.CreateFunctionV2 is null || native.ValueType is null) return;
        nint db = GetHandle(conn);
        if (db == 0) return;
        const int flags = SqliteUtf8 | SqliteDeterministic | SqliteInnocuous;
        // 与 dbx 一致：文本 SQL 里的 if( 会被归一化成 IIF(，但已存进视图/触发器的 "if(" 直接执行时仍需原生函数，所以注册 if(-1) 与 unistr(1)。
        if (!FunctionAvailable(conn, "SELECT if(1, 2, 3)"))
        {
            int rc = CreateFunction(native, db, "if", -1, flags, IfFunctionDelegate);
            if (rc != SqliteOk) throw new InvalidOperationException($"SQLite compatibility function registration failed (if): {RcText(native, rc)}");
        }
        if (!FunctionAvailable(conn, "SELECT unistr('')"))
        {
            int rc = CreateFunction(native, db, "unistr", 1, flags, UnistrFunctionDelegate);
            if (rc != SqliteOk) throw new InvalidOperationException($"SQLite compatibility function registration failed (unistr): {RcText(native, rc)}");
        }
    }

    private static string RcText(NativeExports native, int rc) =>
        native.ErrStr is null ? $"error code {rc}" : Marshal.PtrToStringUTF8(native.ErrStr(rc)) ?? $"error code {rc}";

    private static int CreateFunction(NativeExports native, nint db, string name, int nArg, int flags, SqliteFuncFn func)
    {
        nint namePtr = Utf8String(name);
        try
        {
            return native.CreateFunctionV2!(db, namePtr, nArg, flags, 0, func, null, 0, 0);
        }
        finally
        {
            Marshal.FreeCoTaskMem(namePtr);
        }
    }

    private static bool FunctionAvailable(SqliteConnection conn, string sql)
    {
        try
        {
            using SqliteCommand cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteScalar();
            return true;
        }
        catch
        {
            return false;
        }
    }

    // 委托实例必须保持存活，避免被 GC 回收后原生层持有悬空函数指针。
    private static readonly SqliteFuncFn IfFunctionDelegate = IfCallback;
    private static readonly SqliteFuncFn UnistrFunctionDelegate = UnistrCallback;

    private static void IfCallback(nint context, int argc, nint argv)
    {
        NativeExports native = Native.Value;
        if (argc < 2)
        {
            ResultError(native, context, "if() requires at least two arguments");
            return;
        }
        int i = 0;
        while (i + 1 < argc)
        {
            if (Truthy(native, Marshal.ReadIntPtr(argv, i * IntPtr.Size)))
            {
                CopyValueResult(native, context, Marshal.ReadIntPtr(argv, (i + 1) * IntPtr.Size));
                return;
            }
            i += 2;
        }
        if (argc % 2 == 1) CopyValueResult(native, context, Marshal.ReadIntPtr(argv, (argc - 1) * IntPtr.Size));
        else native.ResultNull!.Invoke(context);
    }

    private static void UnistrCallback(nint context, int argc, nint argv)
    {
        NativeExports native = Native.Value;
        nint value = Marshal.ReadIntPtr(argv, 0);
        int type = native.ValueType!.Invoke(value);
        string input;
        switch (type)
        {
            case SqliteNull:
                native.ResultNull!.Invoke(context);
                return;
            case SqliteInteger:
                input = native.ValueInt64!.Invoke(value).ToString(CultureInfo.InvariantCulture);
                break;
            case SqliteFloat:
            {
                double d = native.ValueDouble!.Invoke(value);
                input = double.IsFinite(d) ? d.ToString("R", CultureInfo.InvariantCulture) : d.ToString(CultureInfo.InvariantCulture);
                break;
            }
            case SqliteText:
            case SqliteBlob:
                input = LossyUtf8(native, value, type == SqliteBlob);
                break;
            default:
                input = "";
                break;
        }
        try
        {
            string output = UnistrText(input);
            ResultText(native, context, output);
        }
        catch (InvalidOperationException ex)
        {
            ResultError(native, context, ex.Message);
        }
    }

    private static string LossyUtf8(NativeExports native, nint value, bool blob)
    {
        nint ptr = blob ? native.ValueBlob!.Invoke(value) : native.ValueText!.Invoke(value);
        int len = native.ValueBytes!.Invoke(value);
        if (ptr == 0 || len <= 0) return "";
        byte[] bytes = new byte[len];
        Marshal.Copy(ptr, bytes, 0, len);
        return Encoding.UTF8.GetString(bytes);
    }

    private static bool Truthy(NativeExports native, nint value)
    {
        int type = native.ValueType!.Invoke(value);
        return type switch
        {
            SqliteNull => false,
            SqliteInteger => native.ValueInt64!.Invoke(value) != 0,
            SqliteFloat => native.ValueDouble!.Invoke(value) != 0.0,
            SqliteText or SqliteBlob => TextNumericTruthy(LossyUtf8(native, value, type == SqliteBlob)),
            _ => false,
        };
    }

    private static bool TextNumericTruthy(string text)
    {
        string trimmed = text.TrimStart();
        for (int end = trimmed.Length; end >= 1; end--)
        {
            string prefix = trimmed[..end];
            if (TryParseF64(prefix, out double value)) return value != 0.0;
        }
        return false;
    }

    private static bool TryParseF64(string text, out double value) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);

    private static void CopyValueResult(NativeExports native, nint context, nint value)
    {
        int type = native.ValueType!.Invoke(value);
        switch (type)
        {
            case SqliteNull:
                native.ResultNull!.Invoke(context);
                break;
            case SqliteInteger:
                native.ResultInt64!.Invoke(context, native.ValueInt64!.Invoke(value));
                break;
            case SqliteFloat:
                native.ResultDouble!.Invoke(context, native.ValueDouble!.Invoke(value));
                break;
            case SqliteText:
                ResultText(native, context, LossyUtf8(native, value, false));
                break;
            case SqliteBlob:
            {
                nint ptr = native.ValueBlob!.Invoke(value);
                int len = native.ValueBytes!.Invoke(value);
                byte[] bytes = new byte[Math.Max(0, len)];
                if (bytes.Length > 0 && ptr != 0) Marshal.Copy(ptr, bytes, 0, bytes.Length);
                ResultBlob(native, context, bytes);
                break;
            }
            default:
                native.ResultNull!.Invoke(context);
                break;
        }
    }

    /// <summary>
    /// 用 SQLite 自身分配器分配结果缓冲区：传入 <c>SQLITE_TRANSIENT</c> 时由 SQLite 复制并释放该块，
    /// 避免把托管堆/CoTaskMem 指针交给 SQLite 释放或造成泄漏。分配失败返回 0（由调用方走静态兜底）。
    /// </summary>
    private static (nint Ptr, int Length) SqliteOwnedBytes(NativeExports native, byte[] bytes)
    {
        MallocFn? alloc = native.Malloc64 ?? native.Malloc;
        if (alloc is null) return (0, bytes.Length);
        nint ptr = alloc(bytes.Length + 1);
        if (ptr == 0) return (0, bytes.Length);
        if (bytes.Length > 0) Marshal.Copy(bytes, 0, ptr, bytes.Length);
        Marshal.WriteByte(ptr, bytes.Length, 0);
        return (ptr, bytes.Length);
    }

    // 分配失败时的静态缓冲（仅在 Malloc 不可用或 OOM 时使用），确保期间不被 GC 移动。
    private sealed class StaticResultBuffers
    {
        public byte[] Text = Array.Empty<byte>();
        public byte[] Blob = Array.Empty<byte>();
        public byte[] Error = Array.Empty<byte>();
    }

    [ThreadStatic] private static StaticResultBuffers? t_staticBuffers;

    private static StaticResultBuffers StaticBuffers => t_staticBuffers ??= new StaticResultBuffers();

    private static void ResultText(NativeExports native, nint context, string text)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        (nint ptr, int length) = SqliteOwnedBytes(native, bytes);
        if (ptr != 0)
        {
            native.ResultText!.Invoke(context, ptr, length, SqliteTransient);
            return;
        }
        StaticResultBuffers buffers = StaticBuffers;
        buffers.Text = bytes;
        fixed (byte* p = buffers.Text)
            native.ResultText!.Invoke(context, (nint)p, length, 0);
    }

    private static void ResultBlob(NativeExports native, nint context, byte[] bytes)
    {
        (nint ptr, int length) = SqliteOwnedBytes(native, bytes);
        if (ptr != 0)
        {
            native.ResultBlob!.Invoke(context, ptr, length, SqliteTransient);
            return;
        }
        StaticResultBuffers buffers = StaticBuffers;
        buffers.Blob = bytes;
        fixed (byte* p = buffers.Blob)
            native.ResultBlob!.Invoke(context, (nint)p, length, 0);
    }

    private static void ResultError(NativeExports native, nint context, string message)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(message);
        (nint ptr, int length) = SqliteOwnedBytes(native, bytes);
        if (ptr != 0)
        {
            native.ResultError!.Invoke(context, ptr, length);
            // sqlite3_result_error 会复制消息内容；释放我们分配的块。
            native.Free?.Invoke(ptr);
            return;
        }
        StaticResultBuffers buffers = StaticBuffers;
        buffers.Error = bytes;
        fixed (byte* p = buffers.Error)
            native.ResultError!.Invoke(context, (nint)p, length);
    }

    internal static string UnistrText(string input)
    {
        char[] chars = input.ToCharArray();
        var result = new StringBuilder(input.Length);
        int i = 0;
        while (i < chars.Length)
        {
            if (chars[i] != '\\')
            {
                result.Append(chars[i]);
                i++;
                continue;
            }
            if (i + 1 >= chars.Length)
            {
                result.Append('\\');
                i++;
                continue;
            }
            switch (chars[i + 1])
            {
                case '\\':
                    result.Append('\\');
                    i += 2;
                    break;
                case '+':
                {
                    string? ch = UnistrCodepoint(chars, i + 2, 6);
                    if (ch is not null) { result.Append(ch); i += 8; }
                    else { result.Append('\\'); i += 1; }
                    break;
                }
                case 'u':
                {
                    string? ch = UnistrCodepoint(chars, i + 2, 4);
                    if (ch is not null) { result.Append(ch); i += 6; }
                    else { result.Append('\\'); i += 1; }
                    break;
                }
                case 'U':
                {
                    string? ch = UnistrCodepoint(chars, i + 2, 8);
                    if (ch is not null) { result.Append(ch); i += 10; }
                    else { result.Append('\\'); i += 1; }
                    break;
                }
                default:
                {
                    string? ch = UnistrCodepoint(chars, i + 1, 4);
                    if (ch is not null) { result.Append(ch); i += 5; }
                    else { result.Append('\\'); i += 1; }
                    break;
                }
            }
        }
        return result.ToString();
    }

    private static string? UnistrCodepoint(char[] chars, int start, int digits)
    {
        if (start + digits > chars.Length) return null;
        int value = 0;
        for (int k = start; k < start + digits; k++)
        {
            int digit = HexDigit(chars[k]);
            if (digit < 0) return null;
            value = (value << 4) | digit;
        }
        if (value > 0x10FFFF || (value >= 0xD800 && value <= 0xDFFF))
            throw new InvalidOperationException("invalid Unicode codepoint: 0x" + value.ToString("X", CultureInfo.InvariantCulture));
        return char.ConvertFromUtf32(value);
    }

    private static int HexDigit(char c) =>
        c is >= '0' and <= '9' ? c - '0'
        : c is >= 'a' and <= 'f' ? c - 'a' + 10
        : c is >= 'A' and <= 'F' ? c - 'A' + 10 : -1;

    // ───────────────────────── SQL 归一化与行返回判定 ─────────────────────────

    private static readonly (string Source, string Replacement)[] FunctionAliases =
    {
        ("if", "IIF"),
        ("substring", "substr"),
    };

    public static string NormalizeSqliteSql(string sql)
    {
        var result = new StringBuilder(sql.Length);
        char[] chars = sql.ToCharArray();
        int len = chars.Length;
        int i = 0;
        while (i < len)
        {
            if (i + 1 < len && chars[i] == '-' && chars[i + 1] == '-')
            {
                while (i < len && chars[i] != '\n')
                {
                    result.Append(chars[i]);
                    i++;
                }
                continue;
            }

            if (i + 1 < len && chars[i] == '/' && chars[i + 1] == '*')
            {
                while (i + 1 < len && !(chars[i] == '*' && chars[i + 1] == '/'))
                {
                    result.Append(chars[i]);
                    i++;
                }
                if (i + 1 < len)
                {
                    result.Append(chars[i]);
                    result.Append(chars[i + 1]);
                    i += 2;
                }
                continue;
            }

            if (chars[i] == '\'')
            {
                result.Append(chars[i]);
                i++;
                while (i < len)
                {
                    if (chars[i] == '\'')
                    {
                        result.Append('\'');
                        i++;
                        if (i < len && chars[i] == '\'')
                        {
                            result.Append('\'');
                            i++;
                        }
                        else
                        {
                            break;
                        }
                    }
                    else
                    {
                        result.Append(chars[i]);
                        i++;
                    }
                }
                continue;
            }

            char prev = i == 0 ? '\0' : chars[i - 1];
            bool boundary = !char.IsLetterOrDigit(prev) && prev != '_' && prev != '.';
            if (boundary)
            {
                string remainingLower = new string(chars, i, len - i).ToLowerInvariant();
                bool matched = false;
                foreach ((string source, string replacement) in FunctionAliases)
                {
                    if (remainingLower.StartsWith(source, StringComparison.Ordinal)
                        && !(i + source.Length < len && chars[i + source.Length] == '_'))
                    {
                        int j = i + source.Length;
                        while (j < len && char.IsWhiteSpace(chars[j])) j++;
                        if (j < len && chars[j] == '(')
                        {
                            result.Append(replacement);
                            result.Append(chars, i + source.Length, j - (i + source.Length));
                            i = j;
                            matched = true;
                            break;
                        }
                    }
                }
                if (matched) continue;
            }

            result.Append(chars[i]);
            i++;
        }
        return result.ToString();
    }

    // ───────────────────────── 首可执行 SQL 词与是否返回行 ─────────────────────────

    private static bool IsAsciiSpace(char c) => c is ' ' or '\t' or '\n' or '\r' or '\f' or '\v';

    /// <summary>
    /// 对应 <c>next_executable_sql_token_with_options</c>（SQLite profile：不支持 <c>//</c> 与 <c>#</c> 行注释）。
    /// </summary>
    internal static string? FirstExecutableSqlToken(string sql)
    {
        int len = sql.Length;
        int i = 0;
        while (i < len)
        {
            while (i < len && (IsAsciiSpace(sql[i]) || sql[i] == '(')) i++;
            if (i >= len) break;

            if (i + 1 < len && sql[i] == '-' && sql[i + 1] == '-')
            {
                i += 2;
                while (i < len && sql[i] != '\n') i++;
                continue;
            }

            if (i + 1 < len && sql[i] == '/' && sql[i + 1] == '*')
            {
                if (i + 2 < len && (sql[i + 2] == '!' || (i + 3 < len && sql[i + 2] == 'M' && sql[i + 3] == '!')))
                {
                    i += sql[i + 2] == '!' ? 3 : 4;
                    while (i < len && (char.IsAsciiDigit(sql[i]) || IsAsciiSpace(sql[i]))) i++;
                    break;
                }
                i += 2;
                while (i + 1 < len && !(sql[i] == '*' && sql[i + 1] == '/')) i++;
                i = Math.Min(i + 2, len);
                continue;
            }

            break;
        }

        int start = i;
        while (i < len && (char.IsAsciiLetter(sql[i]) || sql[i] == '_')) i++;
        return i > start ? sql[start..i] : null;
    }

    internal static bool StartsWithKeyword(string sql, params string[] keywords)
    {
        string? token = FirstExecutableSqlToken(sql);
        if (token is null) return false;
        foreach (string keyword in keywords)
            if (token.Equals(keyword, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>
    /// 对应 dbx <c>sqlite_statement_returns_rows</c>：SELECT/PRAGMA/EXPLAIN/WITH 直接视为返回行；
    /// 其余需为单条 INSERT/UPDATE/DELETE 且带顶层 RETURNING（sqlparser 判定的托管等价实现）。
    /// </summary>
    public static bool StatementReturnsRows(string sql)
    {
        if (StartsWithKeyword(sql, "SELECT", "PRAGMA", "EXPLAIN", "WITH")) return true;
        string? first = FirstExecutableSqlToken(sql);
        if (first is null) return false;
        bool isDml = first.Equals("INSERT", StringComparison.OrdinalIgnoreCase)
            || first.Equals("UPDATE", StringComparison.OrdinalIgnoreCase)
            || first.Equals("DELETE", StringComparison.OrdinalIgnoreCase);
        if (!isDml) return false;
        return IsSingleStatementWithTopLevelReturning(sql);
    }

    private static bool IsSingleStatementWithTopLevelReturning(string sql)
    {
        int len = sql.Length;
        int i = 0;
        int depth = 0;
        bool hasReturning = false;
        bool terminated = false;
        while (i < len)
        {
            char c = sql[i];
            if (c == '-' && i + 1 < len && sql[i + 1] == '-')
            {
                i += 2;
                while (i < len && sql[i] != '\n') i++;
                continue;
            }
            if (c == '/' && i + 1 < len && sql[i + 1] == '*')
            {
                int end = sql.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = end < 0 ? len : end + 2;
                continue;
            }
            if (c is '\'' or '"' or '`')
            {
                i++;
                while (i < len)
                {
                    if (sql[i] == c)
                    {
                        i++;
                        if (i < len && sql[i] == c) { i++; continue; }
                        break;
                    }
                    i++;
                }
                continue;
            }
            if (c == '[')
            {
                i++;
                while (i < len && sql[i] != ']') i++;
                if (i < len) i++;
                continue;
            }
            if (c == '(') { depth++; i++; continue; }
            if (c == ')') { depth = Math.Max(0, depth - 1); i++; continue; }
            if (c == ';')
            {
                terminated = true;
                i++;
                continue;
            }
            if (terminated)
            {
                if (IsAsciiSpace(c)) { i++; continue; }
                // 分号后的注释/空白之外还有内容 → 多语句，非单条。
                return false;
            }
            if (char.IsAsciiLetter(c) || c == '_')
            {
                int start = i;
                while (i < len && (char.IsAsciiLetterOrDigit(sql[i]) || sql[i] == '_')) i++;
                if (depth == 0 && sql.AsSpan(start, i - start).Equals("RETURNING", StringComparison.OrdinalIgnoreCase))
                    hasReturning = true;
                continue;
            }
            i++;
        }
        return hasReturning;
    }

    public static bool IsSqliteTextAffinity(string? declaredType)
    {
        string upper = SqlitePaths.AsciiUpper(declaredType ?? "");
        return upper.Contains("CHAR", StringComparison.Ordinal)
            || upper.Contains("CLOB", StringComparison.Ordinal)
            || upper.Contains("TEXT", StringComparison.Ordinal);
    }
}
