using System.Diagnostics;
using Bridge.Models.Message;
using Microsoft.Extensions.Logging;
using RLBot.Flat;
using MatchPhase = Bridge.Models.Message.MatchPhase;

namespace RLBotCS.ManagerTools;

class MatchStarter(int gamePort, int rlbotSocketsPort)
{
    private static readonly ILogger Logger = Logging.GetLogger("MatchStarter");

    /// <summary>
    /// If not null, then we are waiting for RL to load the map of this config.
    /// Once loaded, we will do car spawning, etc.
    /// </summary>
    private MatchConfigurationT? _deferredMatchConfig;

    /// <summary>The hivemind name map for <see cref="_deferredMatchConfig"/>.</summary>
    private Dictionary<string, string>? _deferredHivemindNameMap;

    /// <summary>
    /// Agent start for a match that already loaded its map. RLBotSim only
    /// receives this start after it accepts the match configuration.
    /// </summary>
    private MatchConfigurationT? _pendingAgentStart;

    /// <summary>The hivemind name map for <see cref="_pendingAgentStart"/>.</summary>
    private Dictionary<string, string>? _pendingAgentStartHivemindNameMap;

    /// <summary>
    /// The most recently loaded match.
    /// </summary>
    private MatchConfigurationT? _matchConfig;

    /// <summary>
    /// If this value is not null,
    /// then a custom map is being loaded.
    /// </summary>
    private CustomMap? _customMap;

    public readonly AgentMapping AgentMapping = new();

    public bool HasSpawnedCars { get; private set; }
    public bool HasSpawnedMap { get; private set; }

    /// <summary>Match phase of the most recently started match.
    /// If null, we have not heard from RL yet (we might not be connected).</summary>
    private MatchPhase? _currentMatchPhase;

    public MatchConfigurationT? GetMatchConfig() => _deferredMatchConfig ?? _matchConfig;

    public void ResetMatchStarting()
    {
        Logger.LogDebug("Reset MatchStarter");
        _deferredMatchConfig = null;
        _deferredHivemindNameMap = null;
        _pendingAgentStart = null;
        _pendingAgentStartHivemindNameMap = null;
        _matchConfig = null;
        HasSpawnedMap = false;
        HasSpawnedCars = false;
    }

    public void SetCurrentMatchPhase(MatchPhase phase, PlayerSpawner spawner)
    {
        bool phaseWasNull = _currentMatchPhase == null;
        if (_currentMatchPhase != phase)
        {
            _currentMatchPhase = phase;
            Logger.LogDebug($"Match Phase: {_currentMatchPhase}");
        }

        // If phase was null, then connection was just established.
        if (phaseWasNull && _deferredMatchConfig is { } matchConfig)
        {
            if (
                matchConfig.ExistingMatchBehavior == ExistingMatchBehavior.ContinueAndSpawn
                && phase is MatchPhase.Inactive or MatchPhase.Ended
            )
            {
                Logger.LogWarning(
                    "ContinueAndSpawn failed because no match is active. Starting a match instead."
                );
                matchConfig.ExistingMatchBehavior = ExistingMatchBehavior.Restart;
            }

            LoadMatch(matchConfig, spawner, _deferredHivemindNameMap ?? []);
            _deferredHivemindNameMap = null;
        }
    }

    public void StartMatch(MatchConfigurationT matchConfig, PlayerSpawner spawner)
    {
        Dictionary<string, string> hivemindNameMap = PreprocessMatch(matchConfig);

        if (!LaunchManager.IsRocketLeagueRunningWithArgs())
        {
            _currentMatchPhase = null;
            LaunchManager.LaunchRocketLeague(
                matchConfig.Launcher,
                matchConfig.LauncherArg,
                gamePort
            );

            if (matchConfig.ExistingMatchBehavior == ExistingMatchBehavior.ContinueAndSpawn)
            {
                Logger.LogWarning(
                    "ContinueAndSpawn failed since RL is not running. Starting a match instead."
                );
                matchConfig.ExistingMatchBehavior = ExistingMatchBehavior.Restart;
            }
        }

        if (_currentMatchPhase == null)
        {
            // Defer start, since we are not connected to RL yet
            ResetMatchStarting();
            _deferredMatchConfig = matchConfig;
            _deferredHivemindNameMap = hivemindNameMap;
            return;
        }

        LoadMatch(matchConfig, spawner, hivemindNameMap);
    }

    public void StartMatch(MatchConfigurationT matchConfig)
    {
        Dictionary<string, string> hivemindNameMap = PreprocessMatch(matchConfig);

        Logger.LogWarning("Launching/detecting RLBotSim is not yet supported.");
        // if (!LaunchManager.IsRocketLeagueRunningWithArgs())
        // {
        //     _currentMatchPhase = null;
        //     LaunchManager.LaunchRocketLeague(
        //         matchConfig.Launcher,
        //         matchConfig.LauncherArg,
        //         gamePort
        //     );

        //     if (matchConfig.ExistingMatchBehavior == ExistingMatchBehavior.ContinueAndSpawn)
        //     {
        //         Logger.LogWarning(
        //             "ContinueAndSpawn failed since RL is not running. Starting a match instead."
        //         );
        //         matchConfig.ExistingMatchBehavior = ExistingMatchBehavior.Restart;
        //     }
        // }

        // if (_currentMatchPhase == null)
        // {
        //     // Defer start, since we are not connected to RL yet
        //     ResetMatchStarting();
        //     _deferredMatchConfig = matchConfig;
        //     return;
        // }

        LoadMatch(matchConfig);

        // RLBotSim starts the agents only after it accepts the configuration.
        _pendingAgentStart = matchConfig;
        _pendingAgentStartHivemindNameMap = hivemindNameMap;
    }

    public void OnMapSpawn(string mapName, PlayerSpawner spawner)
    {
        Logger.LogInformation("Got map info for " + mapName);
        HasSpawnedMap = true;
        if (_customMap is not null)
        {
            _customMap.TryRestoreOriginalMap();
            _customMap = null;
        }

        if (_deferredMatchConfig is { } matchConfig)
        {
            bool spawned = SpawnCars(matchConfig, spawner);
            if (!spawned)
                return;

            _matchConfig = matchConfig;
            _deferredMatchConfig = null;
        }
    }

    public void OnMapSpawn()
    {
        Logger.LogInformation("Got map info");
        HasSpawnedMap = true;
        if (_customMap is not null)
        {
            _customMap.TryRestoreOriginalMap();
            _customMap = null;
        }

        if (_deferredMatchConfig is { } matchConfig)
        {
            _matchConfig = matchConfig;
            _deferredMatchConfig = null;
        }

        StartPendingAgents();
    }

    /// <summary>Starts the agents for the accepted RLBotSim configuration.
    /// RLBotSim sends FieldInfo only after it accepts the configuration.</summary>
    private void StartPendingAgents()
    {
        if (_pendingAgentStart is not { } matchConfig)
            return;

        Dictionary<string, string> hivemindNameMap = _pendingAgentStartHivemindNameMap ?? [];
        _pendingAgentStart = null;
        _pendingAgentStartHivemindNameMap = null;

        if (!ReferenceEquals(matchConfig, _matchConfig))
        {
            Logger.LogWarning("Skipping an agent start for a match that was replaced.");
            return;
        }

        StartBotsAndScripts(matchConfig, hivemindNameMap);
    }

    private static string DedupName(string name, Dictionary<string, int> nameCounts)
    {
        if (nameCounts.TryGetValue(name, out int count))
        {
            nameCounts[name] = ++count;
            name += $" ({count + 1})";
        }
        else
        {
            nameCounts[name] = 0;
        }

        return name;
    }

    private static Dictionary<string, string> PreprocessMatch(MatchConfigurationT matchConfig)
    {
        Dictionary<string, int> playerNames = [];
        Dictionary<string, string> hivemindNameMap = [];

        foreach (var player in matchConfig.PlayerConfigurations)
        {
            // De-duplicating similar names. Overwrites original value.
            switch (player.Variety.Value)
            {
                case CustomBotT config:
                    string playerName = config.Name ?? "";
                    config.Name = DedupName(playerName, playerNames);

                    if (config.Hivemind)
                    {
                        hivemindNameMap[config.Name] = playerName;
                    }
                    break;
                case PsyonixBotT config:
                    config.Name = DedupName(config.Name ?? "", playerNames);
                    break;
            }
        }

        Dictionary<string, int> scriptNames = [];
        foreach (var script in matchConfig.ScriptConfigurations)
        {
            // De-duplicating similar names. Overwrites original value.
            script.Name = DedupName(script.Name ?? "", scriptNames);
        }

        return hivemindNameMap;
    }

    private void StartBotsAndScripts(
        MatchConfigurationT matchConfig,
        IReadOnlyDictionary<string, string> hivemindNameMap
    )
    {
        Logger.LogInformation("Starting bots and scripts...");
        Dictionary<string, PlayerConfigurationT> processes = [];

        foreach (var player in matchConfig.PlayerConfigurations)
        {
            if (player.Variety.Value is CustomBotT config)
            {
                if (config.Hivemind)
                {
                    // only add one process per team
                    // make sure to not accidentally include two bots
                    // with the same names in the same hivemind process
                    string uniqueName =
                        config.RootDir
                        + "_"
                        + config.RunCommand
                        + "_"
                        + hivemindNameMap[config.Name]
                        + "_"
                        + player.Team;

                    if (!processes.ContainsKey(uniqueName))
                        processes[uniqueName] = player;
                }
                else
                {
                    processes[config.Name] = player;
                }
            }
        }

        if (matchConfig.AutoStartAgents)
        {
            LaunchManager.LaunchBots(processes.Values, rlbotSocketsPort);
            LaunchManager.LaunchScripts(matchConfig.ScriptConfigurations, rlbotSocketsPort);
        }
        else
        {
            Logger.LogWarning(
                "AutoStartBots is disabled in match settings. Bots & scripts will not be started automatically!"
            );
        }
    }

    private void LoadMatch(
        MatchConfigurationT matchConfig,
        PlayerSpawner spawner,
        IReadOnlyDictionary<string, string> hivemindNameMap
    )
    {
        StartBotsAndScripts(matchConfig, hivemindNameMap);

        var matchInactive =
            _currentMatchPhase is null or MatchPhase.Inactive or MatchPhase.Ended;
        var shouldSpawnNewMap = matchConfig.ExistingMatchBehavior switch
        {
            ExistingMatchBehavior.ContinueAndSpawn => matchInactive,
            ExistingMatchBehavior.RestartIfDifferent => matchInactive
                || IsDifferentFromLast(matchConfig),
            _ => true,
        };

        if (
            matchConfig.ExistingMatchBehavior == ExistingMatchBehavior.ContinueAndSpawn
            && shouldSpawnNewMap
        )
        {
            Logger.LogWarning(
                "ContinueAndSpawn failed since no match is running. Starting a match instead."
            );
        }

        HasSpawnedMap = !shouldSpawnNewMap;
        HasSpawnedCars = false;

        if (shouldSpawnNewMap)
        {
            _matchConfig = null;
            _deferredMatchConfig = matchConfig;

            var (cmd, customMap) = spawner.SpawnMap(matchConfig);
            _customMap = customMap;

            Logger.LogInformation($"Loading map with command: {cmd}");
        }
        else
        {
            // Despawn cars that aren't in the new match
            if (_matchConfig is { } lastMatchConfig)
            {
                bool despawnHuman = false;
                List<int> toDespawnIds = new(lastMatchConfig.PlayerConfigurations.Count);
                List<string> toDespawnNames = new(lastMatchConfig.PlayerConfigurations.Count);
                for (var i = 0; i < lastMatchConfig.PlayerConfigurations.Count; i++)
                {
                    var lastPlayerConfig = lastMatchConfig.PlayerConfigurations[i];
                    if (lastPlayerConfig.Variety.Type == PlayerClass.Human)
                    {
                        despawnHuman = !matchConfig.PlayerConfigurations.Any(p =>
                            p.Variety.Type == PlayerClass.Human
                        );
                        toDespawnNames.Add($"human (index {i}, team {lastPlayerConfig.Team})");
                        continue;
                    }

                    string lastAgentId = lastPlayerConfig.Variety.Value switch
                    {
                        PsyonixBotT bot => $"psyonix/{bot.BotSkill}",
                        CustomBotT bot => bot.AgentId,
                        _ => "human",
                    };

                    if (matchConfig.PlayerConfigurations.Count <= i)
                    {
                        toDespawnIds.Add(lastPlayerConfig.PlayerId);
                        toDespawnNames.Add(
                            $"{lastAgentId} (index {i}, team {lastPlayerConfig.Team})"
                        );
                        continue;
                    }

                    var playerConfig = matchConfig.PlayerConfigurations[i];
                    string agentId = playerConfig.Variety.Value switch
                    {
                        PsyonixBotT bot => $"psyonix/{bot.BotSkill}",
                        CustomBotT bot => bot.AgentId,
                        _ => "human",
                    };

                    if (
                        lastPlayerConfig.Variety.Type != playerConfig.Variety.Type
                        || lastAgentId != agentId
                        || lastPlayerConfig.Team != playerConfig.Team
                    )
                    {
                        toDespawnIds.Add(lastPlayerConfig.PlayerId);
                        toDespawnNames.Add(
                            $"{lastAgentId} (index {i}, team {lastPlayerConfig.Team})"
                        );
                    }
                }

                if (despawnHuman || toDespawnIds.Count > 0)
                {
                    Logger.LogInformation(
                        "Despawning old player(s): " + string.Join(", ", toDespawnNames)
                    );

                    if (despawnHuman)
                    {
                        spawner.MakeHumanSpectate();
                    }
                    if (toDespawnIds.Count > 0)
                    {
                        spawner.DespawnPlayers(toDespawnIds);
                    }

                    // We can flush C&S despawn commands immediately
                    spawner.Flush();
                }
            }

            // Spawning (existing players will not be spawned again)
            SpawnCars(matchConfig, spawner, true);

            _matchConfig = matchConfig;
            _deferredMatchConfig = null;
        }
    }

    private void LoadMatch(MatchConfigurationT matchConfig)
    {
        // RLBotSim starts the agents only after it accepts the configuration
        // and sends FieldInfo. See StartPendingAgents.

        var matchInactive =
            _currentMatchPhase is null or MatchPhase.Inactive or MatchPhase.Ended;
        var shouldSpawnNewMap = matchConfig.ExistingMatchBehavior switch
        {
            ExistingMatchBehavior.ContinueAndSpawn => matchInactive,
            ExistingMatchBehavior.RestartIfDifferent => matchInactive
                || IsDifferentFromLast(matchConfig),
            _ => true,
        };

        if (
            matchConfig.ExistingMatchBehavior == ExistingMatchBehavior.ContinueAndSpawn
            && shouldSpawnNewMap
        )
        {
            Logger.LogWarning(
                "ContinueAndSpawn failed since no match is running. Starting a match instead."
            );
        }

        HasSpawnedMap = !shouldSpawnNewMap;
        HasSpawnedCars = false;

        if (shouldSpawnNewMap)
        {
            _matchConfig = null;
            _deferredMatchConfig = matchConfig;
        }
        else
        {
            _matchConfig = matchConfig;
            _deferredMatchConfig = null;
        }
    }

    private bool IsDifferentFromLast(MatchConfigurationT matchConfig)
    {
        // Don't consider rendering/state setting/perf monitor because they can be toggled without restarting the match

        var lastMatchConfig = _matchConfig;
        if (lastMatchConfig == null)
            return true;

        if (
            lastMatchConfig.PlayerConfigurations.Count
            != matchConfig.PlayerConfigurations.Count
        )
            return true;

        for (var i = 0; i < lastMatchConfig.PlayerConfigurations.Count; i++)
        {
            var lastPlayerConfig = lastMatchConfig.PlayerConfigurations[i];
            var playerConfig = matchConfig.PlayerConfigurations[i];

            if (
                lastPlayerConfig.Variety.Type != playerConfig.Variety.Type
                || lastPlayerConfig.Team != playerConfig.Team
            )
                return true;

            switch (lastPlayerConfig.Variety.Value)
            {
                case PsyonixBotT lastBot:
                    if (lastBot.BotSkill != playerConfig.Variety.AsPsyonixBot().BotSkill)
                        return true;
                    break;
                case CustomBotT lastBot:
                    if (lastBot.AgentId != playerConfig.Variety.AsCustomBot().AgentId)
                        return true;
                    break;
            }
        }

        var lastMutators = lastMatchConfig.Mutators;
        var mutators = matchConfig.Mutators;

        return lastMatchConfig.Freeplay != matchConfig.Freeplay
            || lastMatchConfig.GameMode != matchConfig.GameMode
            || lastMatchConfig.GameMapUpk != matchConfig.GameMapUpk
            || lastMatchConfig.InstantStart != matchConfig.InstantStart
            || lastMutators.MatchLength != mutators.MatchLength
            || lastMutators.MaxScore != mutators.MaxScore
            || lastMutators.MultiBall != mutators.MultiBall
            || lastMutators.Overtime != mutators.Overtime
            || lastMutators.SeriesLength != mutators.SeriesLength
            || lastMutators.BallMaxSpeed != mutators.BallMaxSpeed
            || lastMutators.BallType != mutators.BallType
            || lastMutators.BallWeight != mutators.BallWeight
            || lastMutators.BallSize != mutators.BallSize
            || lastMutators.BallBounciness != mutators.BallBounciness
            || lastMutators.BoostAmount != mutators.BoostAmount
            || lastMutators.Rumble != mutators.Rumble
            || lastMutators.BoostStrength != mutators.BoostStrength
            || lastMutators.Demolish != mutators.Demolish
            || lastMutators.RespawnTime != mutators.RespawnTime;
    }

    private bool SpawnCars(
        MatchConfigurationT matchConfig,
        PlayerSpawner spawner,
        bool force = false
    )
    {
        // ensure this function is only called once
        // and only if the map has been spawned
        if (!force && (HasSpawnedCars || !HasSpawnedMap))
            return false;

        var (ready, expected) = AgentMapping.GetReadyStatus();
        bool doSpawning = force || !matchConfig.WaitForAgents || ready >= expected;

        if (!doSpawning)
        {
            Logger.LogInformation(
                "Spawning deferred due to unready agents. Ready: " + ready + " / " + expected
            );
            return false;
        }

        HasSpawnedCars = true;

        PlayerConfigurationT? humanConfig = null;
        int numPlayers = matchConfig.PlayerConfigurations.Count;

        for (int i = 0; i < numPlayers; i++)
        {
            var playerConfig = matchConfig.PlayerConfigurations[i];

            switch (playerConfig.Variety.Value)
            {
                case CustomBotT bot:
                    Logger.LogInformation(
                        $"Spawning {bot.Name} (index {i}, team {playerConfig.Team}, aid {bot.AgentId})"
                    );

                    spawner.SpawnBot(playerConfig, BotSkill.Custom, (uint)i);
                    break;
                case PsyonixBotT bot:
                    Logger.LogInformation(
                        $"Spawning {bot.Name} (index {i}, team {playerConfig.Team}, skill {bot.BotSkill})"
                    );

                    var skillEnum = bot.BotSkill switch
                    {
                        PsyonixSkill.Beginner => BotSkill.Intro,
                        PsyonixSkill.Rookie => BotSkill.Easy,
                        PsyonixSkill.Pro => BotSkill.Medium,
                        PsyonixSkill.AllStar => BotSkill.Hard,
                        _ => throw new ArgumentOutOfRangeException(
                            $"{ConfigParser.Fields.CarsList}[{i}].{ConfigParser.Fields.AgentSkill}",
                            "Psyonix skill level is out of range."
                        ),
                    };

                    spawner.SpawnBot(playerConfig, skillEnum, (uint)i);

                    break;
                case HumanT:
                    // This assertion is upheld by the ConfigValidator. We require it, since otherwise
                    // the match config in the server could have a different ordering of players
                    Debug.Assert(
                        i == numPlayers - 1,
                        "Human must be last player in match config."
                    );

                    Logger.LogInformation(
                        $"Spawning human (index {i}, team {playerConfig.Team})"
                    );

                    // Human spawning happens after the loop
                    humanConfig = playerConfig;
                    break;
            }
        }

        // If no human was requested for the match,
        // then make the human spectate so we can start the match
        if (humanConfig is null)
            spawner.MakeHumanSpectate();
        else
            spawner.SpawnHuman(humanConfig, (uint)(numPlayers - 1));

        if (force)
        {
            spawner.Flush();
        }

        return true;
    }

    public void CheckAgentReadyStatus(PlayerSpawner spawner)
    {
        if (_deferredMatchConfig is { } matchConfig && !HasSpawnedCars)
        {
            var (ready, expected) = AgentMapping.GetReadyStatus();
            Logger.LogInformation("Agents ready: " + ready + " / " + expected);

            if (ready >= expected)
            {
                bool spawned = SpawnCars(matchConfig, spawner);
                if (!spawned)
                    return;

                _matchConfig = matchConfig;
                _deferredMatchConfig = null;
            }
        }
        else
        {
            // Something triggered this check even though we are not waiting for match start, so let's log instead
            var (ready, expected) = AgentMapping.GetReadyStatus();
            Logger.LogDebug("Agents ready: " + ready + " / " + expected);
        }
    }

    public bool GetAgentReadyStatus()
    {
        var (ready, expected) = AgentMapping.GetReadyStatus();
        Logger.LogInformation("Agents ready: " + ready + " / " + expected);
        return ready >= expected;
    }
}
