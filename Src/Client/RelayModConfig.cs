using System.Reflection;
using BaseLib.Config;
using BaseLib.Config.UI;
using Godot;

namespace StS2Relay.Client;

public sealed class RelayModConfig : SimpleModConfig
{
    public const string FileName = "sts2relay.cfg";

    public static bool Enabled { get; set; }

    [ConfigTextInput(MaxLength = 32)]
    public static string Nickname { get; set; } = string.Empty;

    public static LinkMode Mode { get; set; } = LinkMode.Relay;

    [ConfigSection("中继")]
    [ConfigVisibleIf(nameof(Mode), LinkMode.Relay)]
    [ConfigTextInput(MaxLength = 253)]
    public static string ServerHost { get; set; } = string.Empty;

    [ConfigSlider(1, 65535)]
    [ConfigVisibleIf(nameof(Mode), LinkMode.Relay)]
    public static int ServerPort { get; set; } = 39000;

    [ConfigButton("测试连接")]
    [ConfigVisibleIf(nameof(Mode), LinkMode.Relay)]
    public static void TestConnection()
    {
        if (!RelayConfig.TryNormalizeEndpoint(
                ServerHost,
                ServerPort,
                out string host,
                out int port,
                out string error))
        {
            ModConfig.ModConfigLogger.Error(error);
            return;
        }

        _ = TestConnectionAsync(host, port);
    }

    [ConfigSection("局域网和直连")]
    [ConfigVisibleIf(nameof(Mode), LinkMode.Lan, LinkMode.Direct)]
    [ConfigTextInput(MaxLength = 253)]
    public static string DirectHost { get; set; } = string.Empty;

    [ConfigSlider(1, 65535)]
    [ConfigVisibleIf(nameof(Mode), LinkMode.Lan, LinkMode.Direct)]
    public static int DirectPort { get; set; } = 39002;

    public RelayModConfig()
        : base(FileName)
    {
    }

    public static void Install()
    {
        if (!File.Exists(ConfigPath()))
        {
            RelayConfig.StoredSettings stored = RelayConfig.ReadStored();
            Enabled = stored.Enabled;
            Nickname = stored.Nickname;
            Mode = stored.Mode;
            ServerHost = stored.ServerHost;
            ServerPort = stored.ServerPort;
            DirectHost = stored.DirectHost;
            DirectPort = stored.DirectPort;
        }

        RelayModConfig config = new();
        ModConfigRegistry.Register(Entry.ModId, config);
        config.ConfigChanged += (_, _) => RelayConfig.PullOfficial();
        config.OnConfigReloaded += RelayConfig.PullOfficial;
        RelayConfig.PullOfficial();
    }

    public override void SetupConfigUI(Control optionContainer)
    {
        AddRow(optionContainer, nameof(Enabled), "开启联机优化", static () => true);
        AddRow(optionContainer, nameof(Nickname), "昵称", static () => true);
        AddRow(optionContainer, nameof(Mode), "联机通道", static () => true);
        Control relayHeader = CreateSectionHeader("中继");
        TrackVisibility(relayHeader, static () => Mode == LinkMode.Relay);
        optionContainer.AddChild(relayHeader);
        AddRow(optionContainer, nameof(ServerHost), "服务器地址", static () => Mode == LinkMode.Relay);
        AddRow(optionContainer, nameof(ServerPort), "服务器端口", static () => Mode == LinkMode.Relay);
        Control testRow = CreateButton("连接测试", "测试连接", TestConnection);
        testRow.Visible = Mode == LinkMode.Relay;
        TrackVisibility(testRow, static () => Mode == LinkMode.Relay);
        optionContainer.AddChild(testRow);
        Control directHeader = CreateSectionHeader("局域网和直连");
        TrackVisibility(directHeader, static () => Mode is LinkMode.Lan or LinkMode.Direct);
        optionContainer.AddChild(directHeader);
        AddRow(optionContainer, nameof(DirectHost), "直连地址", static () => Mode is LinkMode.Lan or LinkMode.Direct);
        AddRow(optionContainer, nameof(DirectPort), "直连端口", static () => Mode is LinkMode.Lan or LinkMode.Direct);
        AddRestoreDefaultsButton(optionContainer);
        SetupFocusNeighbors(optionContainer);
    }

    private static string ConfigPath() =>
        Path.Combine(OS.GetUserDataDir(), "mod_configs", FileName);

    private void AddRow(Control parent, string propertyName, string labelText, Func<bool> visible)
    {
        PropertyInfo property = GetType().GetProperty(propertyName)
            ?? throw new InvalidOperationException("缺少配置项 " + propertyName);
        Control control = CreateControl(property);
        if (property.PropertyType == typeof(LinkMode))
        {
            RelabelMode(control);
        }

        var label = CreateRawLabelControl(labelText, 28);
        NConfigOptionRow row = new(ModPrefix, property.Name, label, control)
        {
            UniqueNameInOwner = true,
            Visible = visible()
        };
        TrackVisibility(row, visible);
        parent.AddChild(row);
    }

    private Control CreateControl(PropertyInfo property)
    {
        if (property.PropertyType == typeof(bool))
        {
            return CreateRawTickboxControl(property);
        }

        if (property.PropertyType == typeof(string))
        {
            return CreateRawLineEditControl(property);
        }

        if (property.PropertyType.IsEnum)
        {
            return CreateRawDropdownControl(property);
        }

        return CreateRawSliderControl(property);
    }

    private void TrackVisibility(Control row, Func<bool> visible)
    {
        void Refresh() => row.Visible = visible();
        Refresh();
        EventHandler changed = (_, _) => Refresh();
        ConfigChanged += changed;
        OnConfigReloaded += Refresh;
        _configChangedHandlers.Add(changed);
        _configReloadedHandlers.Add(Refresh);
    }

    private static void RelabelMode(Control positioner)
    {
        try
        {
            NConfigDropdown? dropdown = null;
            foreach (Node child in positioner.GetChildren())
            {
                if (child is NConfigDropdown found)
                {
                    dropdown = found;
                    break;
                }
            }
            FieldInfo? field = typeof(NConfigDropdown).GetField(
                "_items",
                BindingFlags.Instance | BindingFlags.NonPublic);
            if (dropdown == null ||
                field?.GetValue(dropdown) is not List<NConfigDropdownItem.ItemData> items)
            {
                return;
            }

            List<NConfigDropdownItem.ItemData> relabeled = items
                .Select(item => new NConfigDropdownItem.ItemData(
                    item.Value is LinkMode mode ? ModeLabel(mode) : item.Text,
                    item.Value,
                    item.OnSet))
                .ToList();
            field.SetValue(dropdown, relabeled);
            dropdown.SetFromProperty();
        }
        catch (Exception error)
        {
            RelayLog.Warn("联机通道名称未本地化: " + error.Message);
        }
    }

    private static string ModeLabel(LinkMode mode) => mode switch
    {
        LinkMode.Steam => "Steam",
        LinkMode.Lan => "局域网",
        LinkMode.Direct => "直连 IP",
        _ => "中继"
    };

    private static async Task TestConnectionAsync(string host, int port)
    {
        try
        {
            RelayConnectionTestResult result = await RelayApi.TestServerAsync(
                host,
                port,
                CancellationToken.None);
            if (result.TcpReachable && result.UdpReachable)
            {
                ModConfig.ModConfigLogger.Warn(result.Message, showInGui: true);
            }
            else
            {
                ModConfig.ModConfigLogger.Error(result.Message);
            }
        }
        catch (Exception error)
        {
            ModConfig.ModConfigLogger.Error(RelayApi.DescribeConnectionError(error, host, port));
        }
    }
}
