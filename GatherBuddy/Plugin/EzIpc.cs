using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;

namespace GatherBuddy.Plugin;

internal enum SafeWrapper
{
    None,
    IPCException
}

internal sealed class EzIPCDisposalToken(Action disposeAction) : IDisposable
{
    private int _disposed;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        disposeAction();
    }
}

[AttributeUsage(AttributeTargets.Method | AttributeTargets.Field | AttributeTargets.Property)]
internal class EzIPCAttribute(string? ipcName = null, bool applyPrefix = true) : Attribute
{
    public string? IPCName { get; } = ipcName;
    public bool ApplyPrefix { get; } = applyPrefix;
}

[AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
internal class EzIPCEventAttribute(string? ipcName = null, bool applyPrefix = true) : Attribute
{
    public string? IPCName { get; } = ipcName;
    public bool ApplyPrefix { get; } = applyPrefix;
}

internal static class EzIPC
{
    private static readonly Lock DisposalLock = new();
    private static readonly List<EzIPCDisposalToken> DisposalTokens = [];
    private static int _disposed;

    public static EzIPCDisposalToken[] Init(object instance, string prefix, SafeWrapper safeWrapper = SafeWrapper.None,
        string? aliasPrefix = null)
    {
        var type = instance.GetType();
        return InitType(instance, type, prefix, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, aliasPrefix);
    }

    public static EzIPCDisposalToken[] Init(Type staticType, string prefix, SafeWrapper safeWrapper = SafeWrapper.None)
        => InitType(null, staticType, prefix, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);

    public static void Dispose()
    {
        Interlocked.Exchange(ref _disposed, 1);
        EzIPCDisposalToken[] tokens;
        lock (DisposalLock)
        {
            tokens = [.. DisposalTokens];
            DisposalTokens.Clear();
        }

        foreach (var token in tokens)
        {
            try
            {
                token.Dispose();
            }
            catch (Exception e)
            {
                GatherBuddy.Log?.Error($"Error during IPC disposal: {e.Message}\n{e.StackTrace}");
            }
        }
    }

    private static EzIPCDisposalToken[] InitType(object? instance, Type type, string prefix, BindingFlags flags, string? aliasPrefix = null)
    {
        var tokens = new List<EzIPCDisposalToken>();
        InitProviders(instance, type, prefix, flags, tokens, aliasPrefix);
        InitSubscribers(instance, type, prefix, flags);
        InitEvents(instance, type, prefix, flags, aliasPrefix);
        return [.. tokens];
    }

    private static IEnumerable<string> ProviderNames(string name, bool applyPrefix, string prefix, string? aliasPrefix)
    {
        yield return applyPrefix ? $"{prefix}.{name}" : name;
        if (applyPrefix && aliasPrefix != null && aliasPrefix != prefix)
            yield return $"{aliasPrefix}.{name}";
    }

    private static void InitProviders(object? instance, Type type, string prefix, BindingFlags flags,
        List<EzIPCDisposalToken> tokens, string? aliasPrefix)
    {
        foreach (var method in type.GetMethods(flags))
        {
            var attr = method.GetCustomAttribute<EzIPCAttribute>();
            if (attr == null)
            {
                continue;
            }

            foreach (var fullName in ProviderNames(attr.IPCName ?? method.Name, attr.ApplyPrefix, prefix, aliasPrefix))
            {
                try
                {
                    if (RegisterProvider(fullName, method, instance) is { } token)
                        tokens.Add(token);
                }
                catch (Exception e)
                {
                    GatherBuddy.Log?.Error($"Failed to register IPC provider {fullName}: {e.Message}");
                }
            }
        }
    }

    private static void InitSubscribers(object? instance, Type type, string prefix, BindingFlags flags)
    {
        foreach (var field in type.GetFields(flags))
        {
            var attr = field.GetCustomAttribute<EzIPCAttribute>();
            if (attr == null)
            {
                continue;
            }

            var ipcName = attr.IPCName ?? field.Name;
            var fullName = attr.ApplyPrefix ? $"{prefix}.{ipcName}" : ipcName;

            try
            {
                var fieldType = field.FieldType;
                if (!fieldType.IsGenericType && fieldType != typeof(Action))
                {
                    continue;
                }

                var subscriber = CreateSubscriber(fullName, fieldType);
                if (subscriber != null)
                {
                    field.SetValue(instance, subscriber);
                }
            }
            catch (Exception e)
            {
                GatherBuddy.Log.Error($"Failed to initialize IPC subscriber {fullName}: {e.Message}");
            }
        }
    }

    private static void InitEvents(object? instance, Type type, string prefix, BindingFlags flags, string? aliasPrefix)
    {
        foreach (var field in type.GetFields(flags))
        {
            var attr = field.GetCustomAttribute<EzIPCEventAttribute>();
            if (attr == null)
            {
                continue;
            }

            Delegate? publish = null;
            foreach (var fullName in ProviderNames(attr.IPCName ?? field.Name, attr.ApplyPrefix, prefix, aliasPrefix))
            {
                try
                {
                    if (CreateEventProvider(fullName, field.FieldType) is { } eventProvider)
                        publish = Delegate.Combine(publish, eventProvider);
                    else
                        GatherBuddy.Log.Error($"Failed to create IPC event {fullName}: unsupported type {field.FieldType.Name}");
                }
                catch (Exception e)
                {
                    GatherBuddy.Log.Error($"Failed to initialize IPC event {fullName}: {e}");
                }
            }
            if (publish != null)
                field.SetValue(instance, publish);
        }
    }

    private static EzIPCDisposalToken? RegisterProvider(string name, MethodInfo method, object? instance)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return null;
        }

        var isAction = method.ReturnType == typeof(void);
        var parameters = Array.ConvertAll(method.GetParameters(), parameter => parameter.ParameterType);
        Type[] types = [.. parameters, isAction ? typeof(object) : method.ReturnType];
        var factory = FindPluginInterfaceMethod(nameof(IDalamudPluginInterface.GetIpcProvider), types.Length)
            .MakeGenericMethod(types);
        var provider = (ICallGateProvider)factory.Invoke(Dalamud.PluginInterface, [name])!;
        var register = factory.ReturnType.GetMethod(isAction ? "RegisterAction" : "RegisterFunc")!;
        var callback = method.CreateDelegate(register.GetParameters()[0].ParameterType, instance);
        register.Invoke(provider, [callback]);
        var token = new EzIPCDisposalToken(isAction ? provider.UnregisterAction : provider.UnregisterFunc);
        lock (DisposalLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                token.Dispose();
                return null;
            }

            DisposalTokens.Add(token);
        }

        return token;
    }

    private static MethodInfo FindPluginInterfaceMethod(string name, int genericArity)
    {
        foreach (var m in typeof(IDalamudPluginInterface).GetMethods())
        {
            if (m.Name == name && m.GetGenericArguments().Length == genericArity)
            {
                return m;
            }
        }

        throw new InvalidOperationException($"No {name} method with {genericArity} generic arguments found.");
    }

    private static object? CreateSubscriber(string name, Type delegateType)
    {
        if (delegateType == typeof(Action))
        {
            var provider = Dalamud.PluginInterface.GetIpcSubscriber<object>(name);
            return new Action(() => provider.InvokeAction());
        }

        if (!delegateType.IsGenericType)
        {
            return null;
        }

        var genericDef = delegateType.GetGenericTypeDefinition();
        var genericArgs = delegateType.GetGenericArguments();

        if (genericDef == typeof(Action<>))
        {
            var t1 = genericArgs[0];
            var providerType = typeof(ICallGateSubscriber<,>).MakeGenericType(t1, typeof(object));
            var getSubMethod = FindPluginInterfaceMethod("GetIpcSubscriber", 2)
                .MakeGenericMethod(t1, typeof(object));
            var provider = getSubMethod.Invoke(Dalamud.PluginInterface, [name]);
            var invokeMethod = providerType.GetMethod("InvokeAction");
            return Delegate.CreateDelegate(delegateType, provider, invokeMethod!);
        }

        if (genericDef == typeof(Action<,>))
        {
            Type[] types = [.. genericArgs, typeof(object)];
            var providerType = typeof(ICallGateSubscriber<,,>).MakeGenericType(types);
            var getSubMethod = FindPluginInterfaceMethod("GetIpcSubscriber", types.Length)
                .MakeGenericMethod(types);
            var provider = getSubMethod.Invoke(Dalamud.PluginInterface, [name]);
            var invokeMethod = providerType.GetMethod("InvokeAction");
            return Delegate.CreateDelegate(delegateType, provider, invokeMethod!);
        }

        if (genericDef == typeof(Func<>))
        {
            var tRet = genericArgs[0];
            var providerType = typeof(ICallGateSubscriber<>).MakeGenericType(tRet);
            var getSubMethod = FindPluginInterfaceMethod("GetIpcSubscriber", 1)
                .MakeGenericMethod(tRet);
            var provider = getSubMethod.Invoke(Dalamud.PluginInterface, [name]);
            var invokeMethod = providerType.GetMethod("InvokeFunc");
            return Delegate.CreateDelegate(delegateType, provider, invokeMethod!);
        }

        if (genericDef == typeof(Func<,>))
        {
            var t1 = genericArgs[0];
            var tRet = genericArgs[1];
            var providerType = typeof(ICallGateSubscriber<,>).MakeGenericType(t1, tRet);
            var getSubMethod = FindPluginInterfaceMethod("GetIpcSubscriber", 2)
                .MakeGenericMethod(t1, tRet);
            var provider = getSubMethod.Invoke(Dalamud.PluginInterface, [name]);
            var invokeMethod = providerType.GetMethod("InvokeFunc");
            return Delegate.CreateDelegate(delegateType, provider, invokeMethod!);
        }

        if (genericDef == typeof(Func<,,>))
        {
            var t1 = genericArgs[0];
            var t2 = genericArgs[1];
            var tRet = genericArgs[2];
            var providerType = typeof(ICallGateSubscriber<,,>).MakeGenericType(t1, t2, tRet);
            var getSubMethod = FindPluginInterfaceMethod("GetIpcSubscriber", 3)
                .MakeGenericMethod(t1, t2, tRet);
            var provider = getSubMethod.Invoke(Dalamud.PluginInterface, [name]);
            var invokeMethod = providerType.GetMethod("InvokeFunc");
            return Delegate.CreateDelegate(delegateType, provider, invokeMethod!);
        }

        if (genericDef == typeof(Func<,,,>))
        {
            var t1 = genericArgs[0];
            var t2 = genericArgs[1];
            var t3 = genericArgs[2];
            var tRet = genericArgs[3];
            var providerType = typeof(ICallGateSubscriber<,,,>).MakeGenericType(t1, t2, t3, tRet);
            var getSubMethod = FindPluginInterfaceMethod("GetIpcSubscriber", 4)
                .MakeGenericMethod(t1, t2, t3, tRet);
            var provider = getSubMethod.Invoke(Dalamud.PluginInterface, [name]);
            var invokeMethod = providerType.GetMethod("InvokeFunc");
            return Delegate.CreateDelegate(delegateType, provider, invokeMethod!);
        }

        if (genericDef == typeof(Func<,,,,>))
        {
            var t1 = genericArgs[0];
            var t2 = genericArgs[1];
            var t3 = genericArgs[2];
            var t4 = genericArgs[3];
            var tRet = genericArgs[4];
            var providerType = typeof(ICallGateSubscriber<,,,,>).MakeGenericType(t1, t2, t3, t4, tRet);
            var getSubMethod = FindPluginInterfaceMethod("GetIpcSubscriber", 5)
                .MakeGenericMethod(t1, t2, t3, t4, tRet);
            var provider = getSubMethod.Invoke(Dalamud.PluginInterface, [name]);
            var invokeMethod = providerType.GetMethod("InvokeFunc");
            return Delegate.CreateDelegate(delegateType, provider, invokeMethod!);
        }

        return null;
    }

    private static Delegate? CreateEventProvider(string name, Type delegateType)
    {
        if (delegateType == typeof(Action))
        {
            var provider = Dalamud.PluginInterface.GetIpcProvider<object>(name);
            return new Action(() => SendEvent(name, provider.SendMessage));
        }

        if (!delegateType.IsGenericType)
        {
            return null;
        }

        if (delegateType.GetGenericTypeDefinition() == typeof(Action<>))
        {
            var factory = typeof(EzIPC).GetMethod(nameof(CreatePayloadEvent), BindingFlags.NonPublic | BindingFlags.Static)!;
            return (Delegate?)factory.MakeGenericMethod(delegateType.GetGenericArguments()).Invoke(null, [name]);
        }

        return null;
    }

    private static Action<T> CreatePayloadEvent<T>(string name)
    {
        var provider = Dalamud.PluginInterface.GetIpcProvider<T, object>(name);
        return payload => SendEvent(name, () => provider.SendMessage(payload));
    }

    private static void SendEvent(string name, Action send)
    {
        try
        {
            send();
        }
        catch (Exception ex)
        {
            // A subscriber throwing on one namespace must not block the other namespace.
            GatherBuddy.Log?.Error($"Failed to publish IPC event {name}: {ex}");
        }
    }
}
