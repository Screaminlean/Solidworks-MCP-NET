using System.Dynamic;
using System.Reflection;

namespace Solidworks_MCP_NET.Services;

/// <summary>
/// Late-bound IDispatch wrapper. The built-in C# <c>dynamic</c> COM binder resolves members through the
/// object's ITypeInfo, which fails against SolidWorks 2026 (TYPE_E_ELEMENTNOTFOUND on every call).
/// Plain <see cref="Type.InvokeMember"/> goes straight to IDispatch::Invoke and works, so this wrapper
/// forwards every dynamic member access that way. Returned COM objects are wrapped again.
/// </summary>
public sealed class ComDispatch(object target) : DynamicObject
{
    private readonly object _target = target;

    /// <summary>The COM object behind a wrapper (or the value itself), for places that need the raw object, such as a DispatchWrapper.</summary>
    public static object? Unwrap(object? o) => o is ComDispatch d ? d._target : o;

    /// <summary>Calls a member by name. Use for names that collide with System.Object (e.g. GetType).</summary>
    public object? Com(string name, params object?[] args) => Invoke(name, BindingFlags.InvokeMethod | BindingFlags.GetProperty, args, 0);

    public override bool TryGetMember(GetMemberBinder binder, out object? result)
    {
        result = Invoke(binder.Name, BindingFlags.GetProperty, null, 0);
        return true;
    }

    public override bool TrySetMember(SetMemberBinder binder, object? value)
    {
        Invoke(binder.Name, BindingFlags.SetProperty, [value], 0);
        return true;
    }

    public override bool TryInvokeMember(InvokeMemberBinder binder, object?[]? args, out object? result)
    {
        args ??= [];
        // The "...Doc6 / SaveAs / Save3" family ends with ref int Errors, ref int Warnings; AddMate5 ends with ref int ErrorStatus.
        int byRefTail = binder.Name switch
        {
            "OpenDoc6" or "SaveAs" or "Save3" or "GetMaterialPropertyName2" => 2,
            "AddMate5" or "ActivateDoc3" => 1,
            _ => 0,
        };
        result = Invoke(binder.Name, BindingFlags.InvokeMethod | BindingFlags.GetProperty, args, byRefTail);
        return true;
    }

    public override bool TryConvert(ConvertBinder binder, out object? result)
    {
        result = binder.Type.IsInstanceOfType(_target) ? _target : null;
        return result is not null;
    }

    /// <param name="byRefTail">How many trailing arguments are passed by reference (and copied back).</param>
    private object? Invoke(string name, BindingFlags flags, object?[]? args, int byRefTail)
    {
        args ??= [];
        var send = new object?[args.Length];
        for (int i = 0; i < args.Length; i++) send[i] = args[i] is ComDispatch d ? d._target : args[i];

        ParameterModifier[]? mods = null;
        if (byRefTail > 0 && send.Length >= byRefTail)
        {
            var pm = new ParameterModifier(send.Length);
            for (int i = send.Length - byRefTail; i < send.Length; i++) pm[i] = true;
            mods = [pm];
        }

        object? ret;
        try
        {
            ret = _target.GetType().InvokeMember(name, flags, null, _target, send, mods, null, null);
        }
        catch (TargetInvocationException e) when (e.InnerException is not null)
        {
            throw e.InnerException;
        }

        // Copy by-ref results back to the caller's ref arguments.
        if (mods is not null)
            for (int i = send.Length - byRefTail; i < send.Length; i++) args[i] = send[i];

        return Wrap(ret);
    }

    /// <summary>Wraps COM objects, and COM objects inside object[] arrays (e.g. GetEdges).</summary>
    private static object? Wrap(object? o) => o switch
    {
        null => null,
        object[] arr => arr.Select(Wrap).ToArray(),
        _ when o.GetType().IsCOMObject => new ComDispatch(o),
        _ => o,
    };
}
