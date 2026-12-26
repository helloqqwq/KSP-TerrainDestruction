using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using UnityEngine;

namespace KspTerrainDestruction
{
    /// <summary>
    /// 独立 KSP 模组的存档数据存储：与 ScenarioModule 配合写入 persistent.sfs。
    /// </summary>
    internal static class TerrainScenarioStore
    {
        private static readonly object Sync = new object();
        private static readonly Dictionary<string, ConfigNode> Nodes =
            new Dictionary<string, ConfigNode>(StringComparer.Ordinal);
        private static long _revision;

        public static long Revision
        {
            get
            {
                lock (Sync)
                {
                    return _revision;
                }
            }
        }

        public static ConfigNode Get(string key)
        {
            ValidateKey(key);
            lock (Sync)
            {
                ConfigNode node;
                return Nodes.TryGetValue(key, out node) ? node.CreateCopy() : null;
            }
        }

        public static void Set(string key, ConfigNode node)
        {
            ValidateKey(key);
            lock (Sync)
            {
                if (node == null)
                {
                    Nodes.Remove(key);
                    return;
                }
                ConfigNode copy = node.CreateCopy();
                copy.name = key;
                Nodes[key] = copy;
            }
        }

        public static void LoadFrom(ConfigNode scenarioNode)
        {
            Dictionary<string, ConfigNode> loaded =
                new Dictionary<string, ConfigNode>(StringComparer.Ordinal);

            ConfigNode data = scenarioNode == null ? null : scenarioNode.GetNode("TerrainDestructionData");
            if (data != null)
            {
                ConfigNode[] children = data.GetNodes();
                for (int i = 0; i < children.Length; i++)
                {
                    ConfigNode child = children[i];
                    if (child == null || string.IsNullOrEmpty(child.name))
                    {
                        continue;
                    }
                    ConfigNode copy = child.CreateCopy();
                    copy.name = child.name;
                    loaded[child.name] = copy;
                }
            }

            lock (Sync)
            {
                Nodes.Clear();
                foreach (KeyValuePair<string, ConfigNode> pair in loaded)
                {
                    Nodes[pair.Key] = pair.Value;
                }
                _revision++;
            }
        }

        public static void SaveTo(ConfigNode scenarioNode)
        {
            if (scenarioNode == null)
            {
                return;
            }
            ConfigNode data = scenarioNode.AddNode("TerrainDestructionData");
            lock (Sync)
            {
                foreach (KeyValuePair<string, ConfigNode> pair in Nodes)
                {
                    ConfigNode copy = pair.Value.CreateCopy();
                    copy.name = pair.Key;
                    data.AddNode(copy);
                }
            }
        }

        private static void ValidateKey(string key)
        {
            if (string.IsNullOrEmpty(key))
            {
                throw new ArgumentException("Scenario data key is empty.", "key");
            }
            for (int i = 0; i < key.Length; i++)
            {
                char c = key[i];
                if (!char.IsLetterOrDigit(c) && c != '_' && c != '-' && c != '.')
                {
                    throw new ArgumentException("Scenario data keys may only contain letters, digits, '_', '-' and '.'.", "key");
                }
            }
        }
    }

    /// <summary>
    /// 独立模组自己的 ScenarioModule：保存/读取弹坑事件（不需要热重载加载器）。
    /// </summary>
    [KSPScenario(
        ScenarioCreationOptions.AddToAllGames,
        GameScenes.FLIGHT,
        GameScenes.SPACECENTER,
        GameScenes.TRACKSTATION)]
    public sealed class TerrainScenario : ScenarioModule
    {
        public override void OnLoad(ConfigNode node)
        {
            TerrainScenarioStore.LoadFrom(node);
            TerrainMod.NotifyScenarioLoaded();
        }

        public override void OnSave(ConfigNode node)
        {
            TerrainScenarioStore.SaveTo(node);
        }
    }

    /// <summary>
    /// 地形破坏核心的运行时上下文（日志、存档、命令注册），替代热重载框架的 HotPayloadContext。
    /// </summary>
    internal sealed class TerrainContext
    {
        private readonly Dictionary<string, Func<string, string>> _commands =
            new Dictionary<string, Func<string, string>>(StringComparer.OrdinalIgnoreCase);

        public string Generation
        {
            get { return "standalone"; }
        }

        public string HarmonyId
        {
            get { return "KspTerrainDestruction"; }
        }

        public string GameRoot { get; private set; }
        public string ModDirectory { get; private set; }

        public string PayloadPath
        {
            get
            {
                try { return typeof(TerrainContext).Assembly.Location; }
                catch (Exception) { return string.Empty; }
            }
        }

        public long ScenarioRevision
        {
            get { return TerrainScenarioStore.Revision; }
        }

        public TerrainContext(string gameRoot, string modDirectory)
        {
            GameRoot = gameRoot ?? string.Empty;
            ModDirectory = modDirectory ?? string.Empty;
        }

        public void Log(string message)
        {
            Debug.Log("[KspTerrainDestruction] " + message);
        }

        public ConfigNode LoadScenarioData(string key)
        {
            return TerrainScenarioStore.Get(key);
        }

        public void SaveScenarioData(string key, ConfigNode node)
        {
            TerrainScenarioStore.Set(key, node);
        }

        public void ClearScenarioData(string key)
        {
            TerrainScenarioStore.Set(key, null);
        }

        public void RegisterCommand(string name, Func<string, string> handler)
        {
            if (string.IsNullOrEmpty(name))
            {
                throw new ArgumentException("Command name is empty.", "name");
            }
            name = name.Trim();
            if (name.Length == 0)
            {
                throw new ArgumentException("Command name is empty.", "name");
            }
            for (int i = 0; i < name.Length; i++)
            {
                if (char.IsWhiteSpace(name[i]))
                {
                    throw new ArgumentException("Command names must not contain whitespace.", "name");
                }
            }
            if (handler == null)
            {
                throw new ArgumentNullException("handler");
            }
            if (_commands.ContainsKey(name))
            {
                throw new InvalidOperationException("Command already registered: " + name);
            }
            _commands.Add(name, handler);
        }

        internal bool TryGetCommand(string name, out Func<string, string> handler)
        {
            return _commands.TryGetValue(name, out handler);
        }

        internal string[] GetCommandNames()
        {
            string[] names = new string[_commands.Count];
            _commands.Keys.CopyTo(names, 0);
            Array.Sort(names, StringComparer.OrdinalIgnoreCase);
            return names;
        }
    }

    /// <summary>
    /// 独立 KSP 模组入口：由 KSP 作为 KSPAddon 加载，放入 GameData 即可运行。
    /// 负责初始化地形破坏核心、驱动每帧更新、加载 terrain.cfg，以及可选的本地调试命令端口。
    /// </summary>
    [KSPAddon(KSPAddon.Startup.Instantly, true)]
    public sealed class TerrainMod : MonoBehaviour
    {
        private static TerrainMod _instance;

        private readonly ConcurrentQueue<DebugCommandRequest> _requests = new ConcurrentQueue<DebugCommandRequest>();
        private TerrainContext _context;
        private TerrainPayload _payload;
        private DebugCommandServer _debugServer;
        private int _debugPort;

        private void Awake()
        {
            if (_instance != null)
            {
                Destroy(gameObject);
                return;
            }
            _instance = this;
            DontDestroyOnLoad(gameObject);
            try
            {
                string gameRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
                string assemblyPath = typeof(TerrainMod).Assembly.Location;
                string pluginDir = string.IsNullOrEmpty(assemblyPath) ? string.Empty : Path.GetDirectoryName(assemblyPath);
                string modDir = string.IsNullOrEmpty(pluginDir)
                    ? Path.Combine(gameRoot, "GameData", "KSP-TerrainDestruction")
                    : Path.GetDirectoryName(pluginDir);
                if (string.IsNullOrEmpty(modDir))
                {
                    modDir = Path.Combine(gameRoot, "GameData", "KSP-TerrainDestruction");
                }

                _context = new TerrainContext(gameRoot, modDir);
                _payload = new TerrainPayload();
                _payload.Initialize(_context);

                LoadConfig(Path.Combine(modDir, "terrain.cfg"));
                if (_debugPort > 0)
                {
                    try
                    {
                        _debugServer = new DebugCommandServer(_requests, _debugPort, delegate(string msg) { _context.Log(msg); });
                        _debugServer.Start();
                        _context.Log("debug command server listening on 127.0.0.1:" + _debugPort);
                    }
                    catch (Exception e)
                    {
                        _debugServer = null;
                        _context.Log("debug command server failed: " + e.GetType().Name + ": " + e.Message);
                    }
                }

                _context.Log("KSP-TerrainDestruction initialized; modDir=" + modDir + " debugPort=" + _debugPort);
            }
            catch (Exception e)
            {
                Debug.LogError("[KspTerrainDestruction] init failed: " + e);
            }
        }

        private void LoadConfig(string configPath)
        {
            _debugPort = 0;
            try
            {
                if (string.IsNullOrEmpty(configPath) || !File.Exists(configPath))
                {
                    return;
                }
                string[] lines = File.ReadAllLines(configPath);
                for (int i = 0; i < lines.Length; i++)
                {
                    string line = lines[i].Trim();
                    if (line.Length == 0 || line[0] == '#' || line[0] == ';') continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string key = line.Substring(0, eq).Trim();
                    string value = line.Substring(eq + 1).Trim();
                    if (key.Equals("debugPort", StringComparison.OrdinalIgnoreCase))
                    {
                        int port;
                        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out port) &&
                            port >= 0 && port <= 65535)
                        {
                            _debugPort = port;
                        }
                    }
                }
            }
            catch (Exception e)
            {
                if (_context != null) _context.Log("config load failed: " + e.Message);
            }
        }

        private void Update()
        {
            if (_payload != null)
            {
                try
                {
                    _payload.OnUpdate();
                }
                catch (Exception e)
                {
                    Debug.LogError("[KspTerrainDestruction] OnUpdate failed: " + e);
                }
            }

            if (_context == null) return;
            DebugCommandRequest request;
            while (_requests.TryDequeue(out request))
            {
                string response;
                try
                {
                    response = ExecuteCommand(request.Line);
                }
                catch (Exception e)
                {
                    response = "ERR " + e.GetType().Name + ": " + e.Message;
                }
                request.Response = response;
                request.Done.Set();
            }
        }

        private void FixedUpdate()
        {
            if (_payload == null) return;
            try
            {
                _payload.OnFixedUpdate();
            }
            catch (Exception e)
            {
                Debug.LogError("[KspTerrainDestruction] OnFixedUpdate failed: " + e);
            }
        }

        private void OnDestroy()
        {
            if (_debugServer != null)
            {
                try { _debugServer.Dispose(); } catch (Exception) { }
                _debugServer = null;
            }
            if (_payload != null)
            {
                try { _payload.Shutdown(); } catch (Exception e) { Debug.LogError("[KspTerrainDestruction] Shutdown failed: " + e); }
                _payload = null;
            }
            if (_instance == this) _instance = null;
        }

        internal static void NotifyScenarioLoaded()
        {
            TerrainMod instance = _instance;
            if (instance == null || instance._payload == null) return;
            try
            {
                instance._payload.OnScenarioLoaded();
            }
            catch (Exception e)
            {
                Debug.LogError("[KspTerrainDestruction] OnScenarioLoaded failed: " + e);
            }
        }

        private string ExecuteCommand(string rawLine)
        {
            string line = (rawLine ?? string.Empty).Trim();
            if (line.Length == 0) return "ERR empty command";
            string verb;
            string rest;
            int sp = line.IndexOf(' ');
            if (sp < 0)
            {
                verb = line;
                rest = string.Empty;
            }
            else
            {
                verb = line.Substring(0, sp);
                rest = line.Substring(sp + 1).Trim();
            }
            verb = verb.ToUpperInvariant();

            if (verb == "PING") return "OK pong";
            if (verb == "STATUS")
            {
                return "OK mode=standalone generation=" + (_context == null ? "-" : _context.Generation) +
                       " commands=" + (_context == null ? 0 : _context.GetCommandNames().Length) +
                       " debugPort=" + _debugPort +
                       " scene=" + HighLogic.LoadedScene;
            }
            if (verb == "CMD")
            {
                if (rest.Length == 0) return "ERR usage: CMD <name> [args]";
                string name;
                string args;
                int sp2 = rest.IndexOf(' ');
                if (sp2 < 0)
                {
                    name = rest;
                    args = string.Empty;
                }
                else
                {
                    name = rest.Substring(0, sp2);
                    args = rest.Substring(sp2 + 1).Trim();
                }
                if (_context == null) return "ERR terrain mod not initialized";
                Func<string, string> handler;
                if (!_context.TryGetCommand(name, out handler))
                {
                    return "ERR unknown command: " + name;
                }
                try
                {
                    string result = handler(args);
                    return string.IsNullOrEmpty(result) ? "OK" : "OK " + result;
                }
                catch (Exception e)
                {
                    return "ERR command " + name + " failed: " + e.GetType().FullName + ": " + e.Message;
                }
            }
            return "ERR unknown command: " + verb;
        }
    }

    internal sealed class DebugCommandRequest
    {
        public readonly string Line;
        public readonly ManualResetEventSlim Done = new ManualResetEventSlim(false);
        public string Response;

        public DebugCommandRequest(string line)
        {
            Line = line;
        }
    }

    /// <summary>
    /// 可选的本地调试命令端口（仅监听 127.0.0.1，默认关闭，terrain.cfg 中 debugPort=31080 可开启）。
    /// 协议与 KSP-HotDev 兼容：每行一条 PING / STATUS / CMD &lt;name&gt; [args]。
    /// </summary>
    internal sealed class DebugCommandServer : IDisposable
    {
        private readonly ConcurrentQueue<DebugCommandRequest> _requests;
        private readonly Action<string> _logError;
        private readonly TcpListener _listener;
        private readonly Thread _acceptThread;
        private volatile bool _running;

        public int Port { get; private set; }

        public DebugCommandServer(ConcurrentQueue<DebugCommandRequest> requests, int port, Action<string> logError)
        {
            _requests = requests;
            _logError = logError;
            Port = port;
            _listener = new TcpListener(IPAddress.Loopback, port);
            _acceptThread = new Thread(AcceptLoop);
            _acceptThread.IsBackground = true;
            _acceptThread.Name = "KspTerrainDestruction.DebugCommandServer";
        }

        public void Start()
        {
            _listener.Start();
            _running = true;
            _acceptThread.Start();
        }

        private void AcceptLoop()
        {
            while (_running)
            {
                TcpClient client = null;
                try
                {
                    client = _listener.AcceptTcpClient();
                    ThreadPool.QueueUserWorkItem(HandleClient, client);
                }
                catch (SocketException)
                {
                    if (!_running) break;
                    Thread.Sleep(50);
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (Exception e)
                {
                    if (_running) _logError("debug server accept error: " + e.Message);
                    Thread.Sleep(100);
                }
            }
        }

        private void HandleClient(object state)
        {
            TcpClient client = (TcpClient)state;
            try
            {
                using (client)
                {
                    client.NoDelay = true;
                    client.ReceiveTimeout = 5000;
                    client.SendTimeout = 5000;
                    NetworkStream stream = client.GetStream();
                    UTF8Encoding encoding = new UTF8Encoding(false);
                    using (StreamReader reader = new StreamReader(stream, encoding, false, 4096, true))
                    using (StreamWriter writer = new StreamWriter(stream, encoding, 4096, true))
                    {
                        writer.NewLine = "\n";
                        string line = reader.ReadLine();
                        string response;
                        if (string.IsNullOrEmpty(line))
                        {
                            response = "ERR empty command";
                        }
                        else if (line.Length > 8192)
                        {
                            response = "ERR command too long";
                        }
                        else
                        {
                            DebugCommandRequest request = new DebugCommandRequest(line.Trim());
                            _requests.Enqueue(request);
                            if (!request.Done.Wait(60000))
                            {
                                response = "ERR timeout waiting for KSP main thread";
                            }
                            else
                            {
                                response = request.Response ?? "ERR empty response";
                            }
                        }
                        writer.WriteLine(Sanitize(response, 60000));
                        writer.Flush();
                    }
                }
            }
            catch (Exception e)
            {
                if (_running) _logError("debug client error: " + e.Message);
            }
        }

        private static string Sanitize(string value, int maxLength)
        {
            if (value == null) return string.Empty;
            StringBuilder builder = new StringBuilder(Math.Min(value.Length, maxLength));
            for (int i = 0; i < value.Length && builder.Length < maxLength; i++)
            {
                char c = value[i];
                if (c == '\r' || c == '\n' || c == '\t')
                {
                    if (builder.Length > 0 && builder[builder.Length - 1] != ' ') builder.Append(' ');
                }
                else if (!char.IsControl(c))
                {
                    builder.Append(c);
                }
            }
            return builder.ToString();
        }

        public void Dispose()
        {
            if (!_running) return;
            _running = false;
            try { _listener.Stop(); } catch (Exception) { }
            try
            {
                if (_acceptThread != null && _acceptThread.IsAlive)
                {
                    _acceptThread.Join(1000);
                }
            }
            catch (Exception) { }
        }
    }
}
