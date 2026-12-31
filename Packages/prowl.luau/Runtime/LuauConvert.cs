// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;

using Prowl.Ember;
using Prowl.Runtime.Luau.Native;
using Prowl.Vector;

using static Prowl.Runtime.Luau.Native.LuauNative;

namespace Prowl.Runtime.Luau;

// Values crossing between .NET and Luau.
internal sealed unsafe partial class LuauVm
{
    /// <summary>Pushes a value. One Luau has no type for goes as an object, and a destroyed one as nil.</summary>
    internal void Push(nint state, object? value)
    {
        switch (value)
        {
            case null: pl_push_nil(state); break;
            case bool boolean: pl_push_boolean(state, boolean ? 1 : 0); break;
            case float number: pl_push_number(state, number); break;
            case int number: pl_push_number(state, number); break;
            case double number: pl_push_number(state, number); break;
            case string text: PushString(state, text); break;
            case Float3 vector: pl_push_vector(state, vector.X, vector.Y, vector.Z); break;
            case char character: PushString(state, character.ToString()); break;
            case Enum: PushObject(state, value, shared: true); break;
            case Type type: PushObject(state, LuauTypes.RefTo(type), shared: true); break;
            case LuauReference reference:
                if (!ReferenceEquals(reference._vm, this)) throw new LuauError("this table or function belongs to another scene");
                pl_push_ref(state, reference._ref);
                break;
            case EngineObject { IsDisposed: true }: pl_push_nil(state); break;
            case byte or sbyte or short or ushort or uint or long or ulong or decimal:
                pl_push_number(state, Convert.ToDouble(value, CultureInfo.InvariantCulture));
                break;
            default: PushObject(state, value, shared: value is not ValueType); break;
        }
    }

    internal static void PushString(nint state, string text)
    {
        int size = Encoding.UTF8.GetMaxByteCount(text.Length);
        if (size > 512)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(text);
            fixed (byte* data = bytes) pl_push_string(state, data, (nuint)bytes.Length);
            return;
        }
        byte* buffer = stackalloc byte[size + 1];
        int length = Encoding.UTF8.GetBytes(text, new Span<byte>(buffer, size));
        pl_push_string(state, buffer, (nuint)length);
    }

    internal static string? ReadString(nint state, int index)
    {
        nuint length;
        byte* data = pl_to_string(state, index, &length);
        return data == null ? null : Encoding.UTF8.GetString(data, (int)length);
    }

    /// <summary>The value at an index as .NET would hold it: double, bool, string, Float3, the object itself, or a reference.</summary>
    internal object? Read(nint state, int index)
    {
        switch (pl_type(state, index))
        {
            case LuauType.Boolean: return pl_to_boolean(state, index) != 0;
            case LuauType.Number: return pl_to_number(state, index);
            case LuauType.String: return ReadString(state, index);
            case LuauType.Vector: return ReadVector(state, index);
            case LuauType.Userdata:
                object? found = ObjectAt(state, index);
                return found is LuauTypeRef type ? type.Type : RuntimeHelpers.GetObjectValue(found); // A struct is copied
            case LuauType.Table: return new LuauTable(this, pl_ref(state, index));
            case LuauType.Function: return new LuauFunction(this, pl_ref(state, index), CurrentOwner);
            default: return null;
        }
    }

    internal static Float3 ReadVector(nint state, int index)
    {
        float* v = pl_to_vector(state, index);
        return new Float3(v[0], v[1], v[2]);
    }

    // The component of a script instance, for a self given where an engine function wants the component.
    private LuauScript? ComponentOf(nint state, int index)
    {
        if (index < 0) index = pl_top(state) + index + 1;
        PushString(state, "Component");
        pl_raw_get(state, index);
        var component = ObjectAt(state, -1) as LuauScript;
        pl_set_top(state, -2);
        return component;
    }

    private const int NoMatch = -1;

    /// <summary>
    /// Reads the value at an index as a type. Returns how much of a stretch that is, 0 being exact, for picking between
    /// overloads, or <see cref="NoMatch"/> when it can't be done.
    /// </summary>
    internal int TryConvert(nint state, int index, Type target, out object? value)
    {
        value = null;
        LuauType type = pl_type(state, index);
        Type? underlying = Nullable.GetUnderlyingType(target);

        if (type is LuauType.Nil or LuauType.None) return !target.IsValueType || underlying != null ? 0 : NoMatch;
        if (underlying != null) target = underlying;

        if (target == typeof(object))
        {
            value = Read(state, index);
            return 10;
        }

        switch (type)
        {
            case LuauType.Boolean:
                value = pl_to_boolean(state, index) != 0;
                return target == typeof(bool) ? 0 : NoMatch;

            case LuauType.Number:
                return ConvertNumber(pl_to_number(state, index), target, out value);

            case LuauType.String:
                string text = ReadString(state, index)!;
                if (target == typeof(string)) { value = text; return 0; }
                if (target == typeof(char) && text.Length == 1) { value = text[0]; return 2; }
                if (target.IsEnum && Enum.TryParse(target, text, ignoreCase: false, out value) && !char.IsAsciiDigit(text[0])) return 3;
                if (target == typeof(Type) && LuauTypes.Find(text) is { } named) { value = named; return 3; }
                return Implicit(text, target, out value);

            case LuauType.Vector:
                Float3 vector = ReadVector(state, index);
                value = vector;
                return target == typeof(Float3) ? 0 : Implicit(vector, target, out value);

            case LuauType.Userdata:
                object? found = ObjectAt(state, index);
                if (found is LuauTypeRef reference)
                {
                    value = reference.Type;
                    return target == typeof(Type) ? 0 : NoMatch;
                }
                if (found == null) return NoMatch;
                value = found;
                if (target.IsInstanceOfType(found)) return found.GetType() == target ? 0 : 1;
                return Implicit(found, target, out value);

            case LuauType.Function:
                if (target == typeof(LuauFunction)) { value = Read(state, index); return 0; }
                if (!typeof(MulticastDelegate).IsAssignableFrom(target) || target.IsAbstract) return NoMatch;
                value = ((LuauFunction)Read(state, index)!).ToDelegate(target);
                return value == null ? NoMatch : 1;

            case LuauType.Table:
                if (target == typeof(LuauTable)) { value = new LuauTable(this, pl_ref(state, index)); return 0; }
                if (target.IsAssignableFrom(typeof(LuauScript)))
                {
                    value = ComponentOf(state, index);
                    return value == null ? NoMatch : 1;
                }
                return ConvertList(state, index, target, out value);

            default:
                return NoMatch;
        }
    }

    private static int ConvertNumber(double number, Type target, out object? value)
    {
        value = null;
        bool whole = Math.Floor(number) == number;
        if (target.IsEnum)
        {
            if (!whole || Math.Abs(number) > long.MaxValue / 2d) return NoMatch;
            value = Enum.ToObject(target, (long)number);
            return 6;
        }

        switch (Type.GetTypeCode(target))
        {
            case TypeCode.Double: value = number; return 1;
            case TypeCode.Single: value = (float)number; return whole ? 1 : 0;
            case TypeCode.Decimal when Math.Abs(number) < 1e28: value = (decimal)number; return 3;

            // A number with a fraction never silently loses it to a whole number parameter.
            case TypeCode.Int32 when whole && number is >= int.MinValue and <= int.MaxValue: value = (int)number; return 0;
            case TypeCode.Int64 when whole && Math.Abs(number) < long.MaxValue / 2d: value = (long)number; return 2;
            case TypeCode.UInt32 when whole && number is >= 0 and <= uint.MaxValue: value = (uint)number; return 3;
            case TypeCode.UInt64 when whole && number is >= 0 and < ulong.MaxValue / 2d: value = (ulong)number; return 3;
            case TypeCode.Int16 when whole && number is >= short.MinValue and <= short.MaxValue: value = (short)number; return 4;
            case TypeCode.UInt16 when whole && number is >= 0 and <= ushort.MaxValue: value = (ushort)number; return 4;
            case TypeCode.Byte when whole && number is >= 0 and <= byte.MaxValue: value = (byte)number; return 4;
            case TypeCode.SByte when whole && number is >= sbyte.MinValue and <= sbyte.MaxValue: value = (sbyte)number; return 4;
            default: return Implicit((float)number, target, out value);
        }
    }

    // A list as an array, a List<T> or an interface either fits.
    private int ConvertList(nint state, int index, Type target, out object? value)
    {
        value = null;
        Type? element = target.IsArray && target.GetArrayRank() == 1 ? target.GetElementType()
            : target.IsGenericType && target.GetGenericArguments().Length == 1 ? target.GetGenericArguments()[0] : null;
        if (element == null) return NoMatch;

        bool isList = target.IsGenericType && target.GetGenericTypeDefinition() == typeof(List<>);
        if (!target.IsArray && !isList && !target.IsAssignableFrom(element.MakeArrayType())) return NoMatch;

        if (index < 0) index = pl_top(state) + index + 1;
        int length = pl_length(state, index), worst = 0;
        Array items = Array.CreateInstance(element, length);
        for (int i = 0; i < length; i++)
        {
            pl_raw_get_index(state, index, i + 1);
            int cost = TryConvert(state, -1, element, out object? item);
            pl_set_top(state, -2);
            if (cost == NoMatch) return NoMatch;
            worst = Math.Max(worst, cost);
            items.SetValue(item, i);
        }
        value = isList ? Activator.CreateInstance(target, items) : items;
        return 3 + worst;
    }

    private static readonly ReloadCache<(Type From, Type To), MethodInvoker?> s_implicit = new(FindImplicit);

    private static MethodInvoker? FindImplicit((Type From, Type To) pair)
    {
        foreach (Type owner in (Type[])[pair.To, pair.From])
            foreach (MethodInfo method in owner.GetMethods(BindingFlags.Public | BindingFlags.Static))
                if (method.Name == "op_Implicit" && method.ReturnType == pair.To && method.GetParameters()[0].ParameterType == pair.From)
                    return MethodInvoker.Create(method);
        return null;
    }

    private static int Implicit(object from, Type target, out object? value)
    {
        value = null;
        if (s_implicit[(from.GetType(), target)] is not { } convert) return NoMatch;
        value = convert.Invoke(null, from);
        return 5;
    }

    /// <summary>Reads the value at an index as a type, or throws saying what was wanted and what was given.</summary>
    internal object? Expect(nint state, int index, Type target, string what)
        => TryConvert(state, index, target, out object? value) != NoMatch ? value
            : throw new LuauError($"{what} is {Article(target.Name)}, and can't be set to {Describe(state, index)}");

    private static string Article(string name) => ("AEIOU".Contains(name[0]) ? "an " : "a ") + name;

    /// <summary>What a value is, for an error message.</summary>
    internal string Describe(nint state, int index) => pl_type(state, index) switch
    {
        LuauType.Nil or LuauType.None => "nil",
        LuauType.Userdata => ObjectAt(state, index) switch
        {
            LuauTypeRef type => $"the type {type.Type.Name}",
            { } value => value.GetType().Name,
            null => "userdata",
        },
        LuauType.Number => "number",
        { } type => type.ToString().ToLowerInvariant(),
    };
}
