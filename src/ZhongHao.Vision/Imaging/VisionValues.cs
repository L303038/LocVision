using System.Globalization;

namespace LocVision.Imaging;

/// <summary>图像运算边界的可恢复错误。异常与正常的未检结果分开。</summary>
public sealed class VisionException : Exception
{
    private readonly int _code;
    public VisionException(string message, int code = 0, Exception? inner = null) : base(message, inner) => _code = code;
    public int GetErrorCode() => _code;
}

/// <summary>工具参数和运算结果使用的数值向量。整段存放，避免把每个像素装箱。</summary>
public sealed class VisionValues : IDisposable
{
    private readonly double[]? _numbers;
    private readonly string[]? _strings;
    private object? _owner;
    internal T Require<T>() where T : class => _owner as T ?? throw new VisionException("视觉资源已释放或类型不匹配。");
    internal VisionValues(IDisposable owner) { _owner = owner; }
    public static VisionValues operator +(VisionValues a, double value) => new(Array.ConvertAll(a.DArr, n => n + value));
    public VisionValues(VisionValues a, VisionValues b) => _numbers = [.. a.DArr, .. b.DArr];
    public VisionValues() => _numbers = [];
    public VisionValues(params double[] values) => _numbers = values;
    public VisionValues(params int[] values) => _numbers = Array.ConvertAll(values, v => (double)v);
    public VisionValues(params long[] values) => _numbers = Array.ConvertAll(values, v => (double)v);
    public VisionValues(params string[] values) => _strings = values;
    public int Length => _numbers?.Length ?? _strings?.Length ?? (_owner != null ? 1 : 0);
    public double D => Number(0);
    public int I => checked((int)Math.Round(D, MidpointRounding.AwayFromZero));
    public long L => checked((long)D);
    public IntPtr IP => new(L);
    public string S => Text(0);
    public double[] DArr => _numbers?.ToArray() ?? Enumerable.Range(0, Length).Select(Number).ToArray();
    public long[] LArr => Array.ConvertAll(DArr, v => checked((long)v));
    public string[] SArr => _strings?.ToArray() ?? Enumerable.Range(0, Length).Select(Text).ToArray();
    public VisionValues this[int i] => _numbers != null ? new VisionValues(_numbers[i]) : new VisionValues(Text(i));
    internal bool IsText => _strings is not null;
    internal double Number(int index)
    {
        if (Length == 0) throw new VisionException("测量结果为空。");
        if (_numbers != null) return _numbers[_numbers.Length == 1 ? 0 : index];
        if (_strings != null && double.TryParse(_strings[_strings.Length == 1 ? 0 : index], NumberStyles.Float,
            CultureInfo.InvariantCulture, out var number)) return number;
        throw new VisionException("该项不是数字。");
    }
    internal string Text(int index)
    {
        if (Length == 0) return "";
        if (_strings != null) return _strings[_strings.Length == 1 ? 0 : index];
        return _numbers != null ? Number(index).ToString("R", CultureInfo.InvariantCulture) : "resource";
    }
    public VisionValues TupleSum() => new(_numbers?.Sum() ?? DArr.Sum());
    public VisionValues TupleRad() => new(DArr.Select(v => v * Math.PI / 180).ToArray());
    public static implicit operator VisionValues(int v) => new((double)v);
    public static implicit operator VisionValues(long v) => new((double)v);
    public static implicit operator VisionValues(double v) => new(v);
    public static implicit operator VisionValues(IntPtr v) => new((double)v.ToInt64());
    public static implicit operator VisionValues(string v) => new(v);
    public static implicit operator VisionValues(string[] v) => new(v);
    public static implicit operator VisionValues(double[] v) => new(v);
    public static implicit operator VisionValues(int[] v) => new(v);
    public override string ToString() => S;
    public void Dispose() => (Interlocked.Exchange(ref _owner, null) as IDisposable)?.Dispose();
}
