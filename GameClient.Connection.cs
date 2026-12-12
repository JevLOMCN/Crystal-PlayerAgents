using System;
using System.Net.Sockets;
using System.IO;
using C = ClientPackets;
using S = ServerPackets;

public sealed partial class GameClient
{
    // Bumped for every new TCP connection so loops belonging to an abandoned connection can stop.
    private int _connGen;
    private TaskCompletionSource<bool> _loginOutcome = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private DateTime _loginRetryNotBefore = DateTime.MinValue;
    private bool _loginFatal;

    public async Task ConnectAsync()
    {
        Interlocked.Increment(ref _connGen);
        _receiveStream.SetLength(0);
        _client = new TcpClient { NoDelay = true };
        await _client.ConnectAsync(_config.ServerIP, _config.ServerPort);
        _stream = _client.GetStream();
        UpdateAction("connected");
        _canRun = false;
        FireAndForget(Task.Run(ReceiveLoop));
        FireAndForget(Task.Run(KeepAliveLoop));
        FireAndForget(Task.Run(MaintenanceLoop));
    }

    private void AbandonConnection()
    {
        Interlocked.Increment(ref _connGen); // makes the old loops exit
        try { _stream?.Close(); } catch { }
        _stream = null;
        try { _client?.Close(); } catch { }
        _client = null;
    }

    /// <summary>True when logging in can never succeed with this account (e.g. wrong password), so restarting is pointless.</summary>
    public bool LoginFailedPermanently => _loginFatal;

    private void SignalLoginFailure(string reason, bool fatal = false)
    {
        Log($"Login attempt failed: {reason}");
        if (fatal) _loginFatal = true;
        _loginOutcome.TrySetResult(false);
    }

    /// <summary>
    /// Connects and logs in (registering the account / creating the character only when the server says
    /// they do not exist), and keeps retrying with a growing delay if the server refuses, drops the
    /// connection or stops answering. Returns true once the character is in the game.
    /// </summary>
    public async Task<bool> ConnectAndLoginAsync()
    {
        const int attemptTimeoutMs = 45000;
        var random = new Random();

        for (int attempt = 1; !_cts.IsCancellationRequested; attempt++)
        {
            _loginOutcome = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                UpdateAction(attempt == 1 ? "connecting" : $"connecting (attempt {attempt})");
                await ConnectAsync();
                await LoginAsync();

                var finished = await Task.WhenAny(_classTcs.Task, _loginOutcome.Task, Task.Delay(attemptTimeoutMs, _cts.Token));
                if (finished == _classTcs.Task)
                    return true;

                if (_loginFatal)
                {
                    UpdateAction("login failed (see log)");
                    AbandonConnection();
                    return false;
                }

                if (finished != _loginOutcome.Task)
                    Log($"Login attempt {attempt} timed out");
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (Exception ex)
            {
                Log($"Login attempt {attempt} error: {ex.Message}");
            }

            AbandonConnection();

            // Real-time backoff (the server's IP / login limits are real time): 1s, 2s, 4s ... max 30s, plus jitter.
            double delaySeconds = Math.Min(30, Math.Pow(2, Math.Min(attempt - 1, 5))) + random.NextDouble() * 2;
            var notBefore = _loginRetryNotBefore - DateTime.UtcNow;
            if (notBefore.TotalSeconds > delaySeconds)
                delaySeconds = notBefore.TotalSeconds + 1;

            UpdateAction($"login retry in {delaySeconds:0}s (attempt {attempt} failed)");
            try { await Task.Delay(TimeSpan.FromSeconds(delaySeconds), _cts.Token); }
            catch (OperationCanceledException) { return false; }
        }
        return false;
    }

    public async Task LoginAsync()
    {
        if (_stream == null) return;
        UpdateAction("logging in");
        var ver = new C.ClientVersion { VersionHash = Array.Empty<byte>() };
        await RandomStartupDelayAsync();
        await SendAsync(ver);

        var login = new C.Login { AccountID = _config.AccountID, Password = _config.Password };
        await RandomStartupDelayAsync();
        await SendAsync(login);
    }

    private async Task CreateAccountAsync()
    {
        if (_stream == null) return;
        UpdateAction("creating account");
        var acc = new C.NewAccount
        {
            AccountID = _config.AccountID,
            Password = _config.Password,
            BirthDate = DateTime.UtcNow.Date,
            UserName = _config.AccountID,
            SecretQuestion = string.Empty,
            SecretAnswer = string.Empty,
            EMailAddress = string.Empty
        };
        await RandomStartupDelayAsync();
        await SendAsync(acc);
    }

    private async Task CreateCharacterAsync()
    {
        if (_stream == null) return;
        UpdateAction("creating character");
        var chr = new C.NewCharacter
        {
            Name = _config.CharacterName,
            Gender = (MirGender)_random.Next(Enum.GetValues<MirGender>().Length),
            Class = (MirClass)_random.Next(Enum.GetValues<MirClass>().Length)
        };
        await RandomStartupDelayAsync();
        await SendAsync(chr);
    }
}
