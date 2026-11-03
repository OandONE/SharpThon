using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Sharpton.Core;

/// <summary>
/// Core Python-like built-in functions used by SharpThon.
/// These are language built-ins, not external `require` libraries.
/// </summary>
public static class SharpThonBuiltins
{
    public static int len(object? value)
    {
        if (value is null)
            throw new System.ArgumentException("object of type 'NoneType' has no len()");

        return value switch
        {
            string text => text.Length,
            System.Array array => array.Length,
            ICollection collection => collection.Count,
            IEnumerable enumerable => enumerable.Cast<object?>().Count(),
            _ => throw new System.ArgumentException("object has no len()")
        };
    }

    public static string type(object? value) => value switch
    {
        null => "<class 'NoneType'>",
        bool => "<class 'bool'>",
        byte or sbyte or short or ushort or int or uint or long or ulong => "<class 'int'>",
        float or double or decimal => "<class 'float'>",
        string => "<class 'str'>",
        SharpThonTuple => "<class 'tuple'>",
        System.Collections.IDictionary => "<class 'dict'>",
        System.Collections.Generic.ISet<object?> => "<class 'set'>",
        IEnumerable => "<class 'list'>",
        _ => $"<class '{value.GetType().Name}'>"
    };

    public static string str(object? value) => FormatValue(value);

    private static string FormatValue(object? value)
    {
        if (value is null) return "None";
        if (value is string text) return text;
        if (value is bool b) return b ? "True" : "False";

        if (value is IDictionary dictionary)
        {
            var parts = new List<string>();
            foreach (DictionaryEntry entry in dictionary)
                parts.Add($"{FormatValue(entry.Key)}: {FormatValue(entry.Value)}");
            return "{" + string.Join(", ", parts) + "}";
        }

        if (value is IEnumerable enumerable && value is not byte[])
        {
            var parts = new List<string>();
            foreach (var item in enumerable)
                parts.Add(FormatValue(item));
            return "[" + string.Join(", ", parts) + "]";
        }

        return value.ToString() ?? "None";
    }

    public static int Int(object? value)
    {
        if (value is null) return 0;
        if (value is bool b) return b ? 1 : 0;
        if (value is string text)
            return System.Int32.Parse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture);
        return System.Convert.ToInt32(value, CultureInfo.InvariantCulture);
    }

    public static double Float(object? value)
    {
        if (value is null) return 0.0;
        if (value is bool b) return b ? 1.0 : 0.0;
        if (value is string text)
            return System.Double.Parse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture);
        return System.Convert.ToDouble(value, CultureInfo.InvariantCulture);
    }

    public static bool Bool(object? value)
    {
        if (value is null) return false;
        if (value is string text) return text.Length > 0;
        if (value is ICollection collection) return collection.Count > 0;
        if (value is IEnumerable enumerable) return enumerable.Cast<object?>().Any();
        return value switch
        {
            System.Boolean b => b,
            byte x => x != 0,
            sbyte x => x != 0,
            short x => x != 0,
            ushort x => x != 0,
            int x => x != 0,
            uint x => x != 0,
            long x => x != 0,
            ulong x => x != 0,
            System.Single x => x != 0 && !System.Single.IsNaN(x),
            System.Double x => x != 0 && !System.Double.IsNaN(x),
            decimal x => x != 0,
            _ => true
        };
    }

    public static List<int> range(long stop) => RangeCore(0, stop, 1);
    public static List<int> range(long start, long stop) => RangeCore(start, stop, 1);
    public static List<int> range(long start, long stop, long step) => RangeCore(start, stop, step);

    private static List<int> RangeCore(long start, long stop, long step)
    {
        if (step == 0)
            throw new System.ArgumentException("range() arg 3 must not be zero");

        var result = new List<int>();
        if (step > 0)
        {
            for (var value = start; value < stop; value += step)
            {
                result.Add(checked((int)value));
                if (value > long.MaxValue - step) break;
            }
        }
        else
        {
            for (var value = start; value > stop; value += step)
            {
                result.Add(checked((int)value));
                if (value < long.MinValue - step) break;
            }
        }

        return result;
    }

    public static List<SharpThonTuple> enumerate(object? iterable, long start = 0)
    {
        EnsureEnumerable(iterable, nameof(enumerate));
        var result = new List<SharpThonTuple>();
        var index = start;
        foreach (var item in (IEnumerable)iterable!)
            result.Add(new SharpThonTuple(index++, item));
        return result;
    }

    public static List<SharpThonTuple> zip(params object?[] iterables)
    {
        if (iterables.Length == 0)
            return new List<SharpThonTuple>();

        var enumerators = iterables.Select(x =>
        {
            EnsureEnumerable(x, nameof(zip));
            return ((IEnumerable)x!).GetEnumerator();
        }).ToArray();

        var result = new List<SharpThonTuple>();
        try
        {
            while (enumerators.All(e => e.MoveNext()))
                result.Add(new SharpThonTuple(enumerators.Select(e => e.Current).ToArray()));
        }
        finally
        {
            foreach (var enumerator in enumerators)
                (enumerator as IDisposable)?.Dispose();
        }

        return result;
    }

    public static List<T> sorted<T>(IEnumerable<T> iterable, bool reverse = false)
    {
        var result = iterable.ToList();
        result.Sort(Comparer<T>.Default);
        if (reverse) result.Reverse();
        return result;
    }

    public static List<T> reversed<T>(IEnumerable<T> iterable)
    {
        var result = iterable.ToList();
        result.Reverse();
        return result;
    }

    public static dynamic min(dynamic values)
    {
        EnsureEnumerable(values, nameof(min));
        var items = ((IEnumerable)values).Cast<object?>().ToList();
        if (items.Count == 0) throw new System.InvalidOperationException("min() arg is an empty sequence");
        return items.Aggregate((a, b) => Compare(a, b) <= 0 ? a : b)!;
    }

    public static dynamic min(object? first, object? second, params object?[] rest)
    {
        object? result = Compare(first, second) <= 0 ? first : second;
        foreach (var item in rest)
            if (Compare(item, result) < 0) result = item;
        return result!;
    }

    public static dynamic max(dynamic values)
    {
        EnsureEnumerable(values, nameof(max));
        var items = ((IEnumerable)values).Cast<object?>().ToList();
        if (items.Count == 0) throw new System.InvalidOperationException("max() arg is an empty sequence");
        return items.Aggregate((a, b) => Compare(a, b) >= 0 ? a : b)!;
    }

    public static dynamic max(object? first, object? second, params object?[] rest)
    {
        object? result = Compare(first, second) >= 0 ? first : second;
        foreach (var item in rest)
            if (Compare(item, result) > 0) result = item;
        return result!;
    }

    public static dynamic sum(dynamic values, object? start = null)
    {
        EnsureEnumerable(values, nameof(sum));
        dynamic total = start ?? 0;
        // `item` is statically typed as object; convert it to dynamic so `+=`
        // binds against the runtime type of `total`.
        foreach (var item in (IEnumerable)values)
            total += (dynamic)item!;
        return total;
    }

    public static bool any(dynamic values)
    {
        EnsureEnumerable(values, nameof(any));
        foreach (var item in (IEnumerable)values)
            if (Bool(item)) return true;
        return false;
    }

    public static bool all(dynamic values)
    {
        EnsureEnumerable(values, nameof(all));
        foreach (var item in (IEnumerable)values)
            if (!Bool(item)) return false;
        return true;
    }

    public static List<dynamic> map(Delegate function, params object?[] iterables)
    {
        if (iterables.Length == 0)
            return new List<dynamic>();

        var enums = iterables.Select(x =>
        {
            EnsureEnumerable(x, nameof(map));
            return ((IEnumerable)x!).GetEnumerator();
        }).ToArray();

        var result = new List<dynamic>();
        try
        {
            while (enums.All(e => e.MoveNext()))
            {
                var args = enums.Select(e => e.Current).ToArray();
                result.Add(function.DynamicInvoke(args)!);
            }
        }
        finally
        {
            foreach (var enumerator in enums)
                (enumerator as IDisposable)?.Dispose();
        }

        return result;
    }

    public static List<dynamic> filter(Delegate function, object? iterable)
    {
        EnsureEnumerable(iterable, nameof(filter));
        var result = new List<dynamic>();
        foreach (var item in (IEnumerable)iterable!)
        {
            if (Bool(function.DynamicInvoke(item)))
                result.Add(item);
        }
        return result;
    }

    public static List<dynamic> list(object? iterable = null)
    {
        if (iterable is null) return new List<dynamic>();
        if (iterable is string text) return text.Select(c => (dynamic)c.ToString()).ToList();
        EnsureEnumerable(iterable, nameof(list));
        return ((IEnumerable)iterable!).Cast<object?>().Select(x => (dynamic)x!).ToList();
    }

    public static Dictionary<object, object?> dict(object? iterable = null)
    {
        var result = new Dictionary<object, object?>();
        if (iterable is null) return result;
        if (iterable is System.Collections.IDictionary dictionary)
        {
            foreach (DictionaryEntry entry in dictionary)
                result[entry.Key] = entry.Value;
            return result;
        }

        EnsureEnumerable(iterable, nameof(dict));
        foreach (var item in (IEnumerable)iterable!)
        {
            var pair = item as SharpThonTuple;
            if (pair == null || pair.Count != 2)
                throw new System.ArgumentException("dictionary update sequence element has length other than 2");
            result[pair[0]!] = pair[1];
        }
        return result;
    }

    public static HashSet<object?> set(object? iterable = null)
    {
        if (iterable is null) return new HashSet<object?>();
        EnsureEnumerable(iterable, nameof(set));
        return new HashSet<object?>(((IEnumerable)iterable!).Cast<object?>());
    }

    public static SharpThonTuple tuple(object? iterable = null)
    {
        if (iterable is null) return new SharpThonTuple();
        if (iterable is SharpThonTuple existing) return existing;
        if (iterable is string text) return new SharpThonTuple(text.Select(c => (object)c.ToString()).ToArray());
        EnsureEnumerable(iterable, nameof(tuple));
        return new SharpThonTuple(((IEnumerable)iterable!).Cast<object?>().ToArray());
    }

    private static void EnsureEnumerable(object? value, string function)
    {
        if (value is not IEnumerable)
            throw new System.ArgumentException($"{function}() argument must be iterable");
    }

    private static int Compare(object? left, object? right)
    {
        if (left is null && right is null) return 0;
        if (left is null) return -1;
        if (right is null) return 1;
        if (left is IComparable comparable)
            return comparable.CompareTo(right);
        return string.CompareOrdinal(str(left), str(right));
    }
}

/// <summary>
/// Runtime representation of a Python-like tuple.
/// </summary>
public sealed class SharpThonTuple : IReadOnlyList<object?>
{
    private readonly object?[] _items;

    public SharpThonTuple(params object?[] items)
    {
        _items = items ?? System.Array.Empty<object?>();
    }

    public object? this[int index] => _items[index];
    public int Count => _items.Length;

    public IEnumerator<object?> GetEnumerator() => ((IEnumerable<object?>)_items).GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => _items.GetEnumerator();

    public override string ToString() =>
        "(" + string.Join(", ", _items.Select(FormatValue)) + (_items.Length == 1 ? "," : "") + ")";

    private static string FormatValue(object? value)
    {
        if (value is null) return "None";
        if (value is string text) return text;
        if (value is bool b) return b ? "True" : "False";
        return value.ToString() ?? "None";
    }
}
