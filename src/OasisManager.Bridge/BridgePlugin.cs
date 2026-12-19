using RSBot.Core.Plugins;

namespace OasisManager.Bridge;

/// <summary>
/// OasisBot plugin entry point (the only public plugin type in this assembly).
/// All real work lives in internal helpers so OasisBot's PluginManager sees exactly one plugin.
/// </summary>
public sealed class BridgePlugin : IPlugin
{
    private BridgeRuntime _runtime;

    public string InternalName => "OasisManager.Bridge";

    public void Initialize()
    {
        try
        {
            _runtime ??= new BridgeRuntime();
            _runtime.Start();
        }
        catch
        {
            // A plugin must never prevent OasisBot from starting.
        }
    }

    public void OnLoadCharacter()
    {
        try
        {
            _runtime?.OnCharacterLoaded();
        }
        catch
        {
            // ignore
        }
    }
}
