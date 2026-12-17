using System;
using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Threading;
using BepInEx.Logging;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace CoopDivers.Plugin.Bootstrap;

/// <summary>
/// Opt-in localhost-only HTTP JSON test bridge for automated E2E tests against the real running game.
/// Enabled only when COOP_TEST_PORT env var or --coop-test-port=&lt;port&gt; CLI flag is provided.
/// </summary>
internal sealed class LiveTestBridge : IDisposable
{
    private sealed class PendingRequest
    {
        public HttpListenerContext Context = null!;
        public ManualResetEventSlim Done = new(false);
        public string ResponseJson = "{}";
        public int StatusCode = 200;
    }

    private readonly ManualLogSource _log;
    private readonly Func<string, string, (int Code, string Json)> _handler;
    private readonly ConcurrentQueue<PendingRequest> _queue = new();
    private HttpListener? _listener;
    private Thread? _thread;
    private volatile bool _running;

    public int Port { get; private set; }
    public bool IsRunning => _running;

    public LiveTestBridge(ManualLogSource log, Func<string, string, (int Code, string Json)> handler)
    {
        _log = log;
        _handler = handler;
    }

    public static int ResolveConfiguredPort()
    {
        var cfg = SilentBackgroundMode.ReadE2EConfig();
        if (cfg.TryGetValue("port", out var cfgPortStr) && int.TryParse(cfgPortStr, out int cfgPort) && cfgPort >= 1024 && cfgPort <= 65535)
            return cfgPort;

        var env = Environment.GetEnvironmentVariable("COOP_TEST_PORT");
        if (int.TryParse(env, out int envPort) && envPort >= 1024 && envPort <= 65535)
            return envPort;

        foreach (var arg in Environment.GetCommandLineArgs())
        {
            if (arg.StartsWith("--coop-test-port=", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(arg.Substring("--coop-test-port=".Length), out int cliPort)
                && cliPort >= 1024 && cliPort <= 65535)
                return cliPort;
        }
        return 0;
    }

    public void TryStart()
    {
        int port = ResolveConfiguredPort();
        if (port <= 0) return;

        try
        {
            _listener = new HttpListener();
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            _listener.Start();
            Port = port;
            _running = true;
            _thread = new Thread(ListenLoop) { IsBackground = true, Name = "CoopDivers.LiveTestBridge" };
            _thread.Start();
            _log.LogInfo($"[LiveTestBridge] Listening on http://127.0.0.1:{port}/");
        }
        catch (Exception ex)
        {
            _log.LogWarning($"[LiveTestBridge] Could not start on port {port}: {ex.Message}");
        }
    }

    private void ListenLoop()
    {
        while (_running && _listener != null && _listener.IsListening)
        {
            try
            {
                var ctx = _listener.GetContext();
                var req = new PendingRequest { Context = ctx };
                _queue.Enqueue(req);
                if (!req.Done.Wait(TimeSpan.FromSeconds(15)))
                {
                    req.StatusCode = 504;
                    req.ResponseJson = "{\"error\":\"Unity main-thread dispatch timeout\"}";
                }
                var bytes = Encoding.UTF8.GetBytes(req.ResponseJson);
                ctx.Response.StatusCode = req.StatusCode;
                ctx.Response.ContentType = "application/json; charset=utf-8";
                ctx.Response.ContentLength64 = bytes.Length;
                ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
                ctx.Response.OutputStream.Close();
            }
            catch (HttpListenerException) { break; }
            catch (ObjectDisposedException) { break; }
            catch { }
        }
    }

    public void PumpMainThread()
    {
        int count = 0;
        while (count++ < 16 && _queue.TryDequeue(out var req))
        {
            try
            {
                var path = req.Context.Request.Url?.AbsolutePath ?? "/";
                var query = req.Context.Request.Url?.Query ?? string.Empty;
                var (code, json) = _handler(path, query);
                req.StatusCode = code;
                req.ResponseJson = json;
            }
            catch (Exception ex)
            {
                req.StatusCode = 500;
                req.ResponseJson = $"{{\"error\":\"{EscapeJson(ex.Message)}\"}}";
            }
            finally
            {
                req.Done.Set();
            }
        }
    }

    public static string EscapeJson(string? s)
    {
        if (string.IsNullOrEmpty(s)) return string.Empty;
        return s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "\\r").Replace("\n", "\\n");
    }

    public void Dispose()
    {
        _running = false;
        try { _listener?.Stop(); _listener?.Close(); } catch { }
        _listener = null;
    }
}
