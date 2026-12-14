using System.Reflection;
using System.Reflection.Emit;

namespace StS2Relay.Client;

internal static class BaseLibOptional
{
    private static bool _installed;
    private static object? _config;
    private static PropertyInfo? _enabled;
    private static PropertyInfo? _nickname;
    private static PropertyInfo? _mode;
    private static PropertyInfo? _serverHost;
    private static PropertyInfo? _serverPort;
    private static PropertyInfo? _directHost;
    private static PropertyInfo? _directPort;
    private static MethodInfo? _guiWarn;
    private static MethodInfo? _guiError;

    public static void TryInstall()
    {
        if (_installed || !IsLoaded())
        {
            return;
        }

        try
        {
            Install();
            _installed = true;
            RelayLog.Info("已挂到 BaseLib 模组设置.");
        }
        catch (Exception error)
        {
            _installed = true;
            RelayLog.Warn("BaseLib 设置页没有挂上: " + error.GetBaseException().Message);
        }
    }

    public static void PushFromConfig()
    {
        if (_config == null)
        {
            return;
        }

        Apply(RelayConfig.ReadStored());
        _config.GetType().GetMethod("Save", Type.EmptyTypes)?.Invoke(_config, null);
        _config.GetType().GetMethod("ConfigReloaded", Type.EmptyTypes)?.Invoke(_config, null);
    }

    private static bool IsLoaded() =>
        AppDomain.CurrentDomain.GetAssemblies().Any(assembly =>
            string.Equals(assembly.GetName().Name, "BaseLib", StringComparison.Ordinal));

    private static void Install()
    {
        Assembly baseLib = AppDomain.CurrentDomain.GetAssemblies().First(assembly =>
            string.Equals(assembly.GetName().Name, "BaseLib", StringComparison.Ordinal));
        Type simple = Required(baseLib, "BaseLib.Config.SimpleModConfig");
        Type modConfig = Required(baseLib, "BaseLib.Config.ModConfig");
        Type registry = Required(baseLib, "BaseLib.Config.ModConfigRegistry");

        AssemblyBuilder assembly = AssemblyBuilder.DefineDynamicAssembly(
            new AssemblyName("StS2Relay.DynamicConfig"),
            AssemblyBuilderAccess.Run);
        ModuleBuilder module = assembly.DefineDynamicModule("config");
        TypeBuilder type = module.DefineType(
            "StS2Relay.DynamicRelayConfig",
            TypeAttributes.Public | TypeAttributes.Sealed,
            simple);
        type.DefineDefaultConstructor(MethodAttributes.Public);

        DefineProperty(type, "开启联机优化", typeof(bool));
        FieldBuilder nickname = DefineProperty(type, "昵称", typeof(string), Text(baseLib, 32));
        FieldBuilder mode = DefineProperty(type, "联机通道", typeof(LinkMode));
        FieldBuilder serverHost = DefineProperty(type, "服务器地址", typeof(string), Section(baseLib, "中继"), Text(baseLib, 253));
        FieldBuilder serverPort = DefineProperty(type, "服务器端口", typeof(int), Slider(baseLib));
        FieldBuilder directHost = DefineProperty(type, "直连地址", typeof(string), Section(baseLib, "局域网和直连"), Text(baseLib, 253));
        FieldBuilder directPort = DefineProperty(type, "直连端口", typeof(int), Slider(baseLib));
        EmitDefaults(type, nickname, mode, serverHost, serverPort, directHost, directPort);
        DefineTest(type, baseLib);

        Type created = type.CreateType()
            ?? throw new InvalidOperationException("无法创建 BaseLib 配置类型");
        object config = Activator.CreateInstance(created)
            ?? throw new InvalidOperationException("无法创建 BaseLib 配置");
        _config = config;
        _enabled = created.GetProperty("开启联机优化");
        _nickname = created.GetProperty("昵称");
        _mode = created.GetProperty("联机通道");
        _serverHost = created.GetProperty("服务器地址");
        _serverPort = created.GetProperty("服务器端口");
        _directHost = created.GetProperty("直连地址");
        _directPort = created.GetProperty("直连端口");
        if (_enabled == null || _nickname == null || _mode == null ||
            _serverHost == null || _serverPort == null ||
            _directHost == null || _directPort == null)
        {
            throw new InvalidOperationException("BaseLib 配置项不完整");
        }

        Apply(RelayConfig.ReadStored());
        created.GetMethod("Save", Type.EmptyTypes)?.Invoke(config, null);

        created.GetEvent("ConfigChanged")?.AddEventHandler(config, new EventHandler(OnChanged));
        created.GetEvent("OnConfigReloaded")?.AddEventHandler(config, new Action(Pull));

        MethodInfo register = registry.GetMethod("Register", new[] { typeof(string), modConfig })
            ?? throw new MissingMethodException("ModConfigRegistry.Register");
        register.Invoke(null, new[] { Entry.ModId, config });

        Type? logger = modConfig.GetNestedType("ModConfigLogger");
        _guiWarn = logger?.GetMethod("Warn", new[] { typeof(string), typeof(bool) });
        _guiError = logger?.GetMethod("Error", new[] { typeof(string), typeof(bool) });
    }

    private static void EmitDefaults(
        TypeBuilder type,
        FieldBuilder nickname,
        FieldBuilder mode,
        FieldBuilder serverHost,
        FieldBuilder serverPort,
        FieldBuilder directHost,
        FieldBuilder directPort)
    {
        ConstructorBuilder ctor = type.DefineConstructor(
            MethodAttributes.Private | MethodAttributes.Static,
            CallingConventions.Standard,
            Type.EmptyTypes);
        ILGenerator il = ctor.GetILGenerator();
        il.Emit(OpCodes.Ldstr, string.Empty);
        il.Emit(OpCodes.Stsfld, nickname);
        il.Emit(OpCodes.Ldstr, string.Empty);
        il.Emit(OpCodes.Stsfld, serverHost);
        il.Emit(OpCodes.Ldstr, string.Empty);
        il.Emit(OpCodes.Stsfld, directHost);
        il.Emit(OpCodes.Ldc_I4, (int)LinkMode.Relay);
        il.Emit(OpCodes.Stsfld, mode);
        il.Emit(OpCodes.Ldc_I4, 39000);
        il.Emit(OpCodes.Stsfld, serverPort);
        il.Emit(OpCodes.Ldc_I4, 39002);
        il.Emit(OpCodes.Stsfld, directPort);
        il.Emit(OpCodes.Ret);
    }

    private static FieldBuilder DefineProperty(
        TypeBuilder type,
        string name,
        Type propertyType,
        params CustomAttributeBuilder?[] attributes)
    {
        FieldBuilder field = type.DefineField(
            "_" + name,
            propertyType,
            FieldAttributes.Private | FieldAttributes.Static);
        PropertyBuilder property = type.DefineProperty(name, PropertyAttributes.None, propertyType, null);
        MethodBuilder getter = type.DefineMethod(
            "get_" + name,
            MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.SpecialName | MethodAttributes.HideBySig,
            propertyType,
            Type.EmptyTypes);
        ILGenerator getIl = getter.GetILGenerator();
        getIl.Emit(OpCodes.Ldsfld, field);
        getIl.Emit(OpCodes.Ret);

        MethodBuilder setter = type.DefineMethod(
            "set_" + name,
            MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.SpecialName | MethodAttributes.HideBySig,
            null,
            new[] { propertyType });
        ILGenerator setIl = setter.GetILGenerator();
        setIl.Emit(OpCodes.Ldarg_0);
        setIl.Emit(OpCodes.Stsfld, field);
        setIl.Emit(OpCodes.Ret);

        property.SetGetMethod(getter);
        property.SetSetMethod(setter);
        foreach (CustomAttributeBuilder? attribute in attributes)
        {
            if (attribute != null)
            {
                property.SetCustomAttribute(attribute);
            }
        }

        return field;
    }

    private static void DefineTest(TypeBuilder type, Assembly baseLib)
    {
        MethodBuilder method = type.DefineMethod(
            "测试连接",
            MethodAttributes.Public | MethodAttributes.Static,
            typeof(void),
            Type.EmptyTypes);
        ILGenerator il = method.GetILGenerator();
        il.Emit(OpCodes.Call, typeof(BaseLibOptional).GetMethod(
            nameof(RunTest),
            BindingFlags.NonPublic | BindingFlags.Static)!);
        il.Emit(OpCodes.Ret);
        Type? button = baseLib.GetType("BaseLib.Config.ConfigButtonAttribute");
        ConstructorInfo? ctor = button?.GetConstructor(new[] { typeof(string) });
        if (ctor != null)
        {
            method.SetCustomAttribute(new CustomAttributeBuilder(ctor, new object[] { "测试连接" }));
        }
    }

    private static CustomAttributeBuilder? Slider(Assembly baseLib)
    {
        Type? type = baseLib.GetType("BaseLib.Config.ConfigSliderAttribute");
        ConstructorInfo? ctor = type?.GetConstructor(new[] { typeof(double), typeof(double), typeof(double) });
        return ctor == null ? null : new CustomAttributeBuilder(ctor, new object[] { 1d, 65535d, 1d });
    }

    private static CustomAttributeBuilder? Section(Assembly baseLib, string name)
    {
        Type? type = baseLib.GetType("BaseLib.Config.ConfigSectionAttribute");
        ConstructorInfo? ctor = type?.GetConstructor(new[] { typeof(string) });
        return ctor == null ? null : new CustomAttributeBuilder(ctor, new object[] { name });
    }

    private static CustomAttributeBuilder? Text(Assembly baseLib, int maxLength)
    {
        Type? type = baseLib.GetType("BaseLib.Config.ConfigTextInputAttribute");
        ConstructorInfo? ctor = type?.GetConstructor(Type.EmptyTypes);
        PropertyInfo? length = type?.GetProperty("MaxLength");
        if (ctor == null || length == null)
        {
            return null;
        }

        return new CustomAttributeBuilder(ctor, Array.Empty<object>(), new[] { length }, new object[] { maxLength });
    }

    private static void OnChanged(object? sender, EventArgs args) => Pull();

    private static void Pull()
    {
        if (_enabled == null || _mode?.GetValue(null) is not LinkMode mode)
        {
            return;
        }

        RelayConfig.Save(
            _enabled.GetValue(null) is true,
            _serverHost?.GetValue(null) as string ?? string.Empty,
            _serverPort?.GetValue(null) is int port ? port : 39000,
            _nickname?.GetValue(null) as string ?? string.Empty,
            mode,
            _directHost?.GetValue(null) as string ?? string.Empty,
            _directPort?.GetValue(null) is int directPort ? directPort : 39002);
    }

    private static void Apply(RelayConfig.StoredSettings stored)
    {
        _enabled?.SetValue(null, stored.Enabled);
        _nickname?.SetValue(null, stored.Nickname);
        _mode?.SetValue(null, stored.Mode);
        _serverHost?.SetValue(null, stored.ServerHost);
        _serverPort?.SetValue(null, stored.ServerPort);
        _directHost?.SetValue(null, stored.DirectHost);
        _directPort?.SetValue(null, stored.DirectPort);
    }

    private static void RunTest()
    {
        string hostText = _serverHost?.GetValue(null) as string ?? string.Empty;
        int portValue = _serverPort?.GetValue(null) is int value ? value : 39000;
        if (!RelayConfig.TryNormalizeEndpoint(hostText, portValue, out string host, out int port, out string error))
        {
            Report(error, false);
            return;
        }

        _ = ReportAsync(host, port);
    }

    private static async Task ReportAsync(string host, int port)
    {
        try
        {
            RelayConnectionTestResult result = await RelayApi.TestServerAsync(host, port, CancellationToken.None);
            Report(result.Message, result.TcpReachable && result.UdpReachable);
        }
        catch (Exception error)
        {
            Report(RelayApi.DescribeConnectionError(error, host, port), false);
        }
    }

    private static void Report(string message, bool success)
    {
        if (success)
        {
            if (_guiWarn != null)
            {
                _guiWarn.Invoke(null, new object[] { message, true });
            }
            else
            {
                RelayLog.Info(message);
            }

            return;
        }

        if (_guiError != null)
        {
            _guiError.Invoke(null, new object[] { message, true });
        }
        else
        {
            RelayLog.Warn(message);
        }
    }

    private static Type Required(Assembly assembly, string name) =>
        assembly.GetType(name) ?? throw new InvalidOperationException("缺少类型 " + name);
}
