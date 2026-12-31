using System.Globalization;

namespace ZhongHao.Vision.Services;

// Restricted numeric grammar. Identifiers A..H are read only if used.
// No scripts, reflection, file access or locale-dependent evaluation.
internal sealed class MeasurementFormula
{
    private readonly string _source;
    private readonly Func<string,double> _read;
    private readonly Dictionary<string,double> _inputs = [];
    private int _position, _depth;
    private MeasurementFormula(string formula,Func<string,double> read)
    {
        if (string.IsNullOrWhiteSpace(formula) || formula.Length>2048)
            throw new MeasurementUnavailable("公式不能为空，最长 2048 字符。");
        _source = formula.Replace('×','*').Replace('÷','/').Replace('−','-').Replace('（','(').Replace('）',')').Replace('，',',');
        _read = read;
    }

    internal static double Calculate(string formula,Func<string,double> read)
    {
        var parser = new MeasurementFormula(formula,read);
        double result = parser.Expression();
        parser.Space();
        if (parser._position!=parser._source.Length) throw parser.Error("多余的字符");
        return parser.Finite(result);
    }

    private MeasurementUnavailable Error(string text) => new($"公式第 {_position+1} 位附近，{text}。");
    private char Current => _position < _source.Length ? _source[_position] : '\0';
    private void Space() { while (char.IsWhiteSpace(Current)) _position++; }
    private bool Take(char c)
    {
        Space();
        if (Current!=c) return false;
        _position++;
        return true;
    }
    private double Finite(double number) => double.IsFinite(number) ? number : throw Error("结果非有限值，请检查参数和范围");
    private double Expression()
    {
        double value = Product();
        while (true)
        {
            if (Take('+')) value = Finite(value+Product());
            else if (Take('-')) value = Finite(value-Product());
            else return value;
        }
    }
    private double Product()
    {
        double value = Unary();
        while (true)
        {
            Space();
            char op = Current;
            if (op is not ('*' or '/' or '%')) return value;
            _position++;
            double b = Unary();
            if (b==0 && op!='*') throw Error("除数不能为零");
            value=Finite(op switch { '*'=>value*b, '/'=>value/b, _=>value%b });
        }
    }
    private double Unary()
    {
        if (++_depth>48) throw Error("嵌套超过 48 层");
        try
        {
            if (Take('+')) return Unary();
            if (Take('-')) return -Unary();
            double value = Atom();
            return Take('^') ? Finite(Math.Pow(value,Unary())) : value;
        }
        finally { _depth--; }
    }
    private double Atom()
    {
        if (Take('('))
        {
            double value=Expression();
            if (!Take(')')) throw Error("缺少右括号");
            return value;
        }
        if (Take('π')) return Math.PI;
        int start=_position;
        if (char.IsAsciiDigit(Current) || Current=='.')
        {
            while (char.IsAsciiDigit(Current)) _position++;
            if (Current=='.') { _position++; while(char.IsAsciiDigit(Current)) _position++; }
            if (Current is 'e' or 'E')
            {
                _position++;
                if (Current is '+' or '-') _position++;
                while (char.IsAsciiDigit(Current)) _position++;
            }
            if (!double.TryParse(_source[start.._position],NumberStyles.Float,CultureInfo.InvariantCulture,out var number))
                throw Error("数值无效");
            return Finite(number);
        }
        if (!char.IsAsciiLetter(Current)) throw Error("需要数字、输入 A～H 或函数");
        while (char.IsAsciiLetterOrDigit(Current)) _position++;
        string name = _source[start.._position].ToLowerInvariant();
        if (name=="pi") return Math.PI;
        if (name.Length==1 && name[0] is >= 'a' and <= 'h')
        {
            if (!_inputs.TryGetValue(name,out double input)) _inputs[name] = input = Finite(_read(name.ToUpperInvariant()));
            return input;
        }
        if (!Take('(')) throw Error($"无法识别「{name}」");
        var args = new List<double>();
        do { args.Add(Expression()); } while (Take(','));
        if (!Take(')')) throw Error("函数缺少右括号");
        double x=args[0];
        double radians = Math.IEEERemainder(x,360)*Math.PI/180;
        return Finite((name,args.Count) switch
        {
            ("abs",1)=>Math.Abs(x), ("sqrt",1) when x>=0=>Math.Sqrt(x), ("pow",2)=>Math.Pow(x,args[1]),
            ("round",1)=>Math.Round(x,MidpointRounding.AwayFromZero),
            ("round",2) when args[1]>=0 && args[1]<=15 && args[1]==Math.Truncate(args[1])=>Math.Round(x,(int)args[1],MidpointRounding.AwayFromZero),
            ("floor",1)=>Math.Floor(x), ("ceil",1)=>Math.Ceiling(x),
            ("sin",1)=>Math.Sin(radians), ("cos",1)=>Math.Cos(radians),
            ("tan",1) when Math.Abs(Math.Cos(radians))>1e-12=>Math.Tan(radians),
            ("atan2",2) when x!=0 || args[1]!=0=>Math.Atan2(x,args[1])*180/Math.PI,
            ("hypot",2)=>double.Hypot(x,args[1]),
            ("min",_)=>args.Min(), ("max",_)=>args.Max(), ("avg",_)=>args.Average(), ("sum",_)=>args.Sum(),
            _=>throw Error($"函数「{name}」的名称、参数个数或取值不正确")
        });
    }
}
