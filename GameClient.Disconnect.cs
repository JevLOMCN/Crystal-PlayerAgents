using System;
using System.Threading.Tasks;
using C = ClientPackets;

public sealed partial class GameClient
{
    /// <summary>True when the agent was stopped on purpose (autoscale, isolate...) and must not be restarted.</summary>
    public bool IntentionalDisconnect { get; private set; }

    /// <summary>True when the server connection dropped while in game. The agent stops and can be restarted.</summary>
    public bool ConnectionLost { get; private set; }

    public async Task DisconnectAsync()
    {
        IntentionalDisconnect = true;
        try { FlushSkillStats(true); } catch { }
        try
        {
            if (_stream != null)
                await SendAsync(new C.Disconnect());
        }
        catch { }

        try { _stream?.Close(); } catch { }
        _stream = null;
        try { _client?.Close(); } catch { }
        _client = null;
        _cts.Cancel();
    }

    public void StopProcessing()
    {
        IntentionalDisconnect = true;
        _cts.Cancel();
    }
}
