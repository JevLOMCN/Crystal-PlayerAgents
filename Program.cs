using System.Text.Json;
using System.IO;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Threading;
using ClientPackets;
using Shared;
using System.Linq;
using System.Runtime.InteropServices;

public sealed class AgentConfig
{
    public string AccountID { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public string CharacterName { get; set; } = string.Empty;
}

public sealed class Config
{
    public string ServerIP { get; init; } = "127.0.0.1";
    public int ServerPort { get; init; } = 7000;

    public int PlayerCount { get; set; }
    public int ConcurrentLogins { get; set; } = 50;
    // 0 disables limit
    public int MaximumConnections { get; set; } = 0;
    public bool AutoScale { get; set; } = true;
    public double AutoScaleMinCpu { get; set; } = 50.0;
    public double AutoScaleMaxCpu { get; set; } = 60.0;
    public int AutoScaleBatchSize { get; set; } = 50;
    public bool Debug { get; set; } = false;
    // Let the bots swap items they cannot use with bots that can (needs the server's player trading enabled).
    public bool Trading { get; set; } = true;
    // Must match the server's Settings.ini [Game] GameSpeed. The agents then run all their delays,
    // cooldowns and exp/hour measurements in game time. 1 = normal speed.
    public double GameSpeed { get; set; } = 1.0;
    // Folder containing the client's .map files. Point this straight at the client's Map folder
    // (relative paths are relative to where the agent is started) to avoid keeping a copy.
    public string MapDirectory { get; set; } = "Maps";
    // Path to the client's Shared.dll (or the folder containing it). Empty = use the copy next to the exe.
    public string SharedDllPath { get; set; } = string.Empty;
    // Single agent fields for backwards compatibility
    public string AccountID { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public string CharacterName { get; set; } = string.Empty;

    public List<AgentConfig>? Agents { get; set; }
}

internal class Program
{
    private const int STD_OUTPUT_HANDLE = -11;

    [StructLayout(LayoutKind.Sequential)]
    private struct COORD
    {
        public short X;
        public short Y;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct CONSOLE_FONT_INFO_EX
    {
        public uint cbSize;
        public uint nFont;
        public COORD dwFontSize;
        public int FontFamily;
        public int FontWeight;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string FaceName;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetCurrentConsoleFontEx(IntPtr consoleOutput, bool maximumWindow, ref CONSOLE_FONT_INFO_EX consoleCurrentFontEx);

    private static void SetConsoleFontSize(short size)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return;

        try
        {
            var handle = GetStdHandle(STD_OUTPUT_HANDLE);
            var info = new CONSOLE_FONT_INFO_EX
            {
                cbSize = (uint)Marshal.SizeOf<CONSOLE_FONT_INFO_EX>(),
                FaceName = "Consolas",
                FontFamily = 0,
                FontWeight = 400,
                dwFontSize = new COORD { X = 0, Y = size }
            };

            SetCurrentConsoleFontEx(handle, false, ref info);
        }
        catch
        {
            // ignored
        }
    }

    private static void WaitForExit()
    {
        Console.WriteLine("Press any key to exit...");
        Console.ReadKey(true);
    }

    private static void ParseArgs(string[] args, int startIndex, Config cfg)
    {
        for (int i = startIndex; i < args.Length; i++)
        {
            string arg = args[i];
            string? value = null;
            if (arg.Contains('='))
            {
                var parts = arg.Split('=', 2);
                arg = parts[0];
                value = parts[1];
            }
            switch (arg)
            {
                case "--account":
                case "-a":
                    value ??= i + 1 < args.Length ? args[++i] : null;
                    if (value != null) cfg.AccountID = value;
                    break;
                case "--password":
                case "-p":
                    value ??= i + 1 < args.Length ? args[++i] : null;
                    if (value != null) cfg.Password = value;
                    break;
                case "--character":
                case "-c":
                    value ??= i + 1 < args.Length ? args[++i] : null;
                    if (value != null) cfg.CharacterName = value;
                    break;
                default:
                    Console.WriteLine($"Unknown argument '{arg}'");
                    break;
            }
        }
    }

    // Kept in its own method, and Main kept free of Shared types, so these checks can run
    // and explain the problem before anything that needs the client files is touched.
    private static readonly System.Text.RegularExpressions.Regex PathSettingRegex =
        new("(\"(?:MapDirectory|SharedDllPath)\"\\s*:\\s*\")(.*?)(\"\\s*(?:,|\\}|\\r|\\n|$))",
            System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// Lets Windows paths be typed naturally in config.json: a single backslash in the MapDirectory
    /// or SharedDllPath value (C:\Client\Map) is treated as a literal backslash instead of a bad JSON escape.
    /// Already doubled backslashes (C:\\Client\\Map) and forward slashes keep working.
    /// </summary>
    private static string FixPathBackslashes(string json)
    {
        return PathSettingRegex.Replace(json, m =>
        {
            string value = m.Groups[2].Value;
            const string marker = "\u0001";
            value = value.Replace("\\\\", marker).Replace("\\", "\\\\").Replace(marker, "\\\\");
            return m.Groups[1].Value + value + m.Groups[3].Value;
        });
    }

    private static readonly JsonSerializerOptions ConfigJsonOptions = new()
    {
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    // Reads only the SharedDllPath setting so it is known before any Shared type is touched.
    private static string? ReadConfiguredSharedPath(string[] args)
    {
        try
        {
            var configPath = args.Length > 0 && !args[0].StartsWith("-") ? args[0] : "config.json";
            if (!File.Exists(configPath)) return null;
            using var doc = JsonDocument.Parse(FixPathBackslashes(File.ReadAllText(configPath)),
                new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("SharedDllPath", out var p) && p.ValueKind == JsonValueKind.String)
                return p.GetString();
        }
        catch
        {
            // config problems are reported later by the normal config loading
        }
        return null;
    }

    private static bool CheckSharedDll(string? configuredPath)
    {
        string sharedDll;
        if (string.IsNullOrWhiteSpace(configuredPath))
        {
            sharedDll = Path.Combine(AppContext.BaseDirectory, "Shared.dll");
        }
        else
        {
            sharedDll = Path.GetFullPath(configuredPath.Trim());
            if (Directory.Exists(sharedDll))
                sharedDll = Path.Combine(sharedDll, "Shared.dll");
        }

        if (!File.Exists(sharedDll))
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine("WARNING: Shared.dll was not found:");
            Console.WriteLine($"  {sharedDll}");
            Console.WriteLine("  Either copy Shared.dll from your game client folder next to the agent executable,");
            Console.WriteLine("  or set \"SharedDllPath\" in config.json to the client's Shared.dll (or its folder),");
            Console.WriteLine("  then start the agent again.");
            Console.ResetColor();
            return false;
        }

        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            try
            {
                // Load the client's copy first so the agent uses the exact version the client does.
                System.Runtime.Loader.AssemblyLoadContext.Default.LoadFromAssemblyPath(sharedDll);
                Console.WriteLine($"Using Shared.dll: {sharedDll}");
            }
            catch (Exception ex)
            {
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine($"ERROR: Could not load Shared.dll from '{sharedDll}': {ex.Message}");
                Console.ResetColor();
                return false;
            }
        }

        return true;
    }

    private static bool CheckMapDirectory(string configuredDir)
    {
        string mapDir = Path.GetFullPath(configuredDir);
        if (!Directory.Exists(mapDir))
        {
            try
            {
                Directory.CreateDirectory(mapDir);
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.WriteLine("WARNING: The map folder was not found, so an empty one has been created:");
            }
            catch (Exception ex)
            {
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine($"ERROR: The map folder was not found and could not be created ({ex.Message}):");
            }
            Console.WriteLine($"  {mapDir}");
            Console.WriteLine("  Either copy the client's .map files into it, or set \"MapDirectory\" in config.json to the client's Map folder,");
            Console.WriteLine("  then start the agent again.");
            Console.ResetColor();
            return false;
        }

        if (!Directory.EnumerateFiles(mapDir, "*.map", SearchOption.AllDirectories).Any())
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine("WARNING: The map folder contains no .map files:");
            Console.WriteLine($"  {mapDir}");
            Console.WriteLine("  Either copy the client's .map files into it, or set \"MapDirectory\" in config.json to the client's Map folder,");
            Console.WriteLine("  then start the agent again.");
            Console.ResetColor();
            return false;
        }

        return true;
    }

    private static async Task Main(string[] args)
    {
        if (!CheckSharedDll(ReadConfiguredSharedPath(args)))
        {
            WaitForExit();
            return;
        }

        await RunAsync(args);
    }

    private static async Task RunAsync(string[] args)
    {
        try
        {
            var configPath = "config.json";
            var index = 0;

            if (index < args.Length && !args[index].StartsWith("-"))
            {
                configPath = args[index];
                index++;
            }

            if (!File.Exists(configPath))
            {
                try
                {
                    var template = new Config
                    {
                        PlayerCount = 1,
                        Agents = new List<AgentConfig>()
                    };
                    var json = JsonSerializer.Serialize(template, new JsonSerializerOptions { WriteIndented = true });
                    File.WriteAllText(configPath, json);
                    Console.ForegroundColor = ConsoleColor.Yellow;
                    Console.WriteLine($"WARNING: Config file '{configPath}' was not found, so a default one has been created:");
                    Console.WriteLine($"  {Path.GetFullPath(configPath)}");
                    Console.WriteLine("  Edit it (ServerIP, ServerPort, PlayerCount, MapDirectory, SharedDllPath), then start the agent again.");
                    Console.WriteLine("  Tip: set MapDirectory and SharedDllPath to your client folder to avoid copying those files.");
                }
                catch (Exception ex)
                {
                    Console.ForegroundColor = ConsoleColor.Red;
                    Console.WriteLine($"ERROR: Config file '{configPath}' not found and a default could not be created: {ex.Message}");
                }
                Console.ResetColor();
                WaitForExit();
                return;
            }

            Config config;
            try
            {
                var text = FixPathBackslashes(await File.ReadAllTextAsync(configPath));
                config = JsonSerializer.Deserialize<Config>(text, ConfigJsonOptions) ?? new Config();
            }
            catch (JsonException ex)
            {
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine($"ERROR: '{configPath}' is not valid JSON: {ex.Message}");
                Console.WriteLine("  Check for a missing comma or quote near that line. (Windows paths may use single backslashes, doubled backslashes or forward slashes.)");
                Console.ResetColor();
                WaitForExit();
                return;
            }
            ParseArgs(args, index, config);

            TradeBroker.Enabled = config.Trading;
            GameClock.Speed = config.GameSpeed <= 0 ? 1.0 : config.GameSpeed;
            if (GameClock.Speed != 1.0)
                Console.WriteLine($"Game speed x{GameClock.Speed:0.##} (make sure the server's GameSpeed is set to the same value)");

            var mapDirectory = string.IsNullOrWhiteSpace(config.MapDirectory)
                ? PlayerAgents.Map.MapManager.DefaultMapDirectory
                : config.MapDirectory.Trim();
            PlayerAgents.Map.MapManager.MapDirectory = mapDirectory;
            if (!CheckMapDirectory(mapDirectory))
            {
                WaitForExit();
                return;
            }
            Console.WriteLine($"Using map folder: {Path.GetFullPath(mapDirectory)}");

            var memoryDir = Path.Combine(AppContext.BaseDirectory, "memory");
            Directory.CreateDirectory(memoryDir);

            var playersDir = Path.Combine(memoryDir, "players");
            var playerMemory = new PlayerPersonalityMemoryBank(playersDir);

            var npcFile = Path.Combine(memoryDir, "npc_memory.json");
            var npcMemory = new NpcMemoryBank(npcFile);

            var moveFile = Path.Combine(memoryDir, "movement_memory.json");
            var movementMemory = new MapMovementMemoryBank(moveFile);

            var expRateFile = Path.Combine(memoryDir, "exp_rate_memory.json");
            var expRateMemory = new MapExpRateMemoryBank(expRateFile);

            var monsterFile = Path.Combine(memoryDir, "monster_memory.json");
            var monsterMemory = new MonsterMemoryBank(monsterFile);

            var skillStats = new SkillStatsMemoryBank(Path.Combine(memoryDir, "skill_stats_memory_v2.json"));
            var deathMemory = new DeathMemoryBank(Path.Combine(memoryDir, "death_memory.json"));

            var safezoneFile = Path.Combine(memoryDir, "safezone_memory.json");
            var safezoneMemory = new SafezoneMemoryBank(safezoneFile);

            MapTeleportMemoryBank.Instance = new MapTeleportMemoryBank(Path.Combine(memoryDir, "map_teleport_memory.json"));
            NpcMemoryBank.Instance = npcMemory;
            NpcButtonMemoryBank.Instance = new NpcButtonMemoryBank(npcMemory);

            var navManager = new NavDataManager();

            List<AgentConfig> agentConfigs;
            if (config.PlayerCount > 0)
            {
                agentConfigs = Enumerable.Range(1, config.PlayerCount)
                    .Select(i => new AgentConfig
                    {
                        AccountID = $"acc{i:D3}",
                        Password = $"pass{i:D3}",
                        CharacterName = $"hero{i}"
                    }).ToList();
            }
            else if (config.Agents != null && config.Agents.Count > 0)
            {
                agentConfigs = config.Agents;
            }
            else
            {
                agentConfigs = new List<AgentConfig>
                {
                    new AgentConfig
                    {
                        AccountID = config.AccountID,
                        Password = config.Password,
                        CharacterName = config.CharacterName
                    }
                };
            }

            SetConsoleFontSize(5);

            IAgentLogger logger = agentConfigs.Count > 1
                ? new SummaryAgentLogger(config.Debug) as IAgentLogger
                : new NullAgentLogger();

            if (agentConfigs.Count > 1)
                Console.SetOut(TextWriter.Null);

            foreach (var agent in agentConfigs)
            {
                logger.RegisterAgent(string.IsNullOrEmpty(agent.CharacterName) ? agent.AccountID : agent.CharacterName);
            }

            var semaphore = new SemaphoreSlim(config.ConcurrentLogins > 0 ? config.ConcurrentLogins : 50);
            var clientLock = new object();
            var runningClients = new List<GameClient>();
            int nextIndex = agentConfigs.Count;
            bool autoScaleEnabled = config.AutoScale;

            async Task IsolateAsync(GameClient isolator)
            {
                autoScaleEnabled = false;
                isolator.BeginIsolationKeepAlive();
                List<GameClient> toDrop;
                lock (clientLock)
                    toDrop = runningClients.Where(c => c != isolator).ToList();

                foreach (var c in toDrop)
                    c.StopProcessing();

                foreach (var c in toDrop)
                {
                    await c.DisconnectAsync();
                    lock (clientLock) runningClients.Remove(c);
                    logger.RemoveAgent(c.PlayerName);
                    await Task.Delay(500);
                }
                isolator.EndIsolationKeepAlive();
            }

            GameClient CreateClient(AgentConfig agent, GameClient? replacing)
            {
                var agentCfg = new Config
                {
                    ServerIP = config.ServerIP,
                    ServerPort = config.ServerPort,
                    AccountID = agent.AccountID,
                    Password = agent.Password,
                    CharacterName = agent.CharacterName
                };

                var client = new GameClient(agentCfg, npcMemory, movementMemory, expRateMemory, monsterMemory, safezoneMemory, playerMemory, navManager, logger, skillStats, deathMemory);
                client.IsolateCommandReceived += () => _ = IsolateAsync(client);
                lock (clientLock)
                {
                    // A restarted agent takes the place of its dead predecessor so the agent count stays the same.
                    int idx = replacing == null ? -1 : runningClients.IndexOf(replacing);
                    if (idx >= 0) runningClients[idx] = client;
                    else runningClients.Add(client);
                }
                return client;
            }

            // Runs one agent and, if its connection is lost while playing (server restart, timeout, kick...),
            // starts it again with the same account so the number of agents stays at what the config asks for.
            async Task SuperviseAgentAsync(AgentConfig agent, GameClient client)
            {
                var random = new Random();
                while (true)
                {
                    try
                    {
                        await RunAgentAsync(client, semaphore);
                    }
                    catch (Exception ex)
                    {
                        client.LogError($"Agent error (restarting): {ex}");
                    }

                    // Stopped on purpose (autoscale / isolate) or login is hopeless (e.g. wrong password): leave it stopped.
                    if (client.IntentionalDisconnect || client.LoginFailedPermanently)
                        return;

                    try { await client.DisconnectAsync(); } catch { }
                    client.UpdateAction("reconnecting");

                    // Real time, with jitter so a server restart does not make every agent reconnect at once.
                    await Task.Delay(TimeSpan.FromSeconds(3 + random.NextDouble() * 7));

                    await semaphore.WaitAsync();
                    client = CreateClient(agent, client);
                }
            }

            async Task StartAgentAsync(AgentConfig agent)
            {
                await semaphore.WaitAsync();
                var client = CreateClient(agent, null);
                _ = Task.Run(() => SuperviseAgentAsync(agent, client));
            }

            foreach (var agent in agentConfigs)
            {
                lock (clientLock)
                {
                    if (config.MaximumConnections > 0 && runningClients.Count >= config.MaximumConnections)
                        break;
                }
                await StartAgentAsync(agent);
            }

            if (config.AutoScale)
            {
                _ = Task.Run(async () =>
                {
                    var cpu = new CpuMonitor();
                    int low = 0;
                    int high = 0;
                    while (autoScaleEnabled)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(5));
                        var usage = cpu.GetCpuUsage();

                        if (usage < config.AutoScaleMinCpu)
                        {
                            low += 5;
                            high = 0;
                        }
                        else if (usage > config.AutoScaleMaxCpu)
                        {
                            high += 5;
                            low = 0;
                        }
                        else
                        {
                            low = high = 0;
                        }

                        if (low >= 10)
                        {
                            low = 0;
                            for (int i = 0; i < config.AutoScaleBatchSize; i++)
                            {
                                lock (clientLock)
                                {
                                    if (config.MaximumConnections > 0 && runningClients.Count >= config.MaximumConnections)
                                        break;
                                }

                                var idx = Interlocked.Increment(ref nextIndex);
                                var ac = new AgentConfig
                                {
                                    AccountID = $"acc{idx:D3}",
                                    Password = $"pass{idx:D3}",
                                    CharacterName = $"hero{idx}"
                                };
                                logger.RegisterAgent(ac.CharacterName);
                                await StartAgentAsync(ac);
                                await Task.Delay(200);
                            }
                        }

                        if (high >= 5)
                        {
                            high = 0;
                            List<GameClient> toDrop;
                            lock (clientLock)
                                toDrop = runningClients.TakeLast(config.AutoScaleBatchSize).ToList();

                            foreach (var c in toDrop)
                            {
                                await c.DisconnectAsync();
                                lock (clientLock) runningClients.Remove(c);
                                logger.RemoveAgent(c.PlayerName);
                                await Task.Delay(200);
                            }
                        }
                    }
                });
            }

            await Task.Delay(-1);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Fatal error: {ex}");
            WaitForExit();
        }
    }

    private static async Task RunAgentAsync(
        GameClient client,
        SemaphoreSlim? loginLimiter = null)
    {
        bool loggedIn;
        try
        {
            // Retries on its own (reconnecting with a growing delay) until the character is in the game.
            loggedIn = await client.ConnectAndLoginAsync();
        }
        finally
        {
            loginLimiter?.Release();
        }

        if (!loggedIn)
        {
            client.UpdateAction("login failed");
            return;
        }

        var playerClass = await client.WaitForClassAsync();
        BaseAI ai = playerClass switch
        {
            MirClass.Warrior => new WarriorAI(client),
            MirClass.Wizard => new WizardAI(client),
            MirClass.Taoist => new TaoistAI(client),
            MirClass.Assassin => new AssassinAI(client),
            MirClass.Archer => new ArcherAI(client),
            _ => new BaseAI(client)
        };

        // Player trading only works when both sides have it switched on (the @AllowTrade command).
        if (TradeBroker.Enabled)
            await client.SetAllowTradeAsync(true);

        client.UpdateAction("running AI");
        try
        {
            await ai.RunAsync();
        }
        finally
        {
            TradeBroker.Unregister(ai);
        }
        var name = client.PlayerName;
        client.UpdateAction("AI stopped");
    }
}
