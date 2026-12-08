using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>
/// One long-lived Node process for a test class (use it as an xUnit class fixture: <c>IClassFixture&lt;NodeRunner&gt;</c>).
/// Each <see cref="Run(string)"/> sends one script to it and gets back what the script printed with console.log.
/// A script runs as the body of a new async function, so it has a scope of its own (top-level await works, and a
/// dynamic import of a wwwroot module by its file address too). After it ends, every global it added or changed
/// (document, fetch, localStorage, a fake timer ...) is put back, so one test cannot leak into the next. The wwwroot
/// modules themselves stay loaded for the whole class, which is what makes a class fast; a test that needs fresh
/// module state must not keep it in a module.
/// Without Node on the machine every call returns null and the tests do nothing, as before. A script error, an
/// unhandled rejection or a run longer than <see cref="Timeout"/> fails the test with Node's own error text.
/// </summary>
public sealed class NodeRunner : IDisposable
{
    /// <summary>The longest one script may run before the process is killed and the test fails.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(90);

    private const string Server = """
        import { createInterface } from 'node:readline';
        import { inspect } from 'node:util';
        const AsyncFunction = Object.getPrototypeOf(async function () {}).constructor;
        const keep = new Map(Object.getOwnPropertyNames(globalThis).map(k => [k, Object.getOwnPropertyDescriptor(globalThis, k)]));
        const original = { log: console.log, info: console.info, error: console.error, warn: console.warn, exit: process.exit };
        const write = text => process.stdout.write(text);
        const background = [];
        process.on('unhandledRejection', e => background.push(String(e?.stack ?? e)));
        process.on('uncaughtException', e => background.push(String(e?.stack ?? e)));
        const restore = () => {
          for (const k of Object.getOwnPropertyNames(globalThis)) if (!keep.has(k)) { try { delete globalThis[k]; } catch { /* kept */ } }
          for (const [k, d] of keep) {
            const now = Object.getOwnPropertyDescriptor(globalThis, k);
            if (!now || now.value !== d.value || now.get !== d.get || now.set !== d.set) { try { Object.defineProperty(globalThis, k, d); } catch { /* kept */ } }
          }
        };
        const text = x => (typeof x === 'string' ? x : inspect(x));
        for await (const line of createInterface({ input: process.stdin })) {
          const { script } = JSON.parse(line);
          const lines = [];
          const errors = [];
          background.length = 0;
          console.log = console.info = (...a) => { lines.push(a.map(text).join(' ')); };
          console.error = console.warn = (...a) => { errors.push(a.map(text).join(' ')); };
          process.exit = () => { throw new Error('A test script called process.exit(); it would end the shared Node process.'); };
          let reply;
          try {
            await new AsyncFunction(script)();
            await new Promise(r => setImmediate(r));
            reply = background.length ? { ok: false, error: background.join('\n') } : { ok: true, out: lines.join('\n') };
          } catch (e) {
            reply = { ok: false, error: String(e?.stack ?? e) + (errors.length ? '\n' + errors.join('\n') : '') };
          } finally {
            Object.assign(console, { log: original.log, info: original.info, error: original.error, warn: original.warn });
            process.exit = original.exit;
            restore();
          }
          write(JSON.stringify(reply) + '\n');
        }
        """;

    private readonly object gate = new();
    private readonly StringBuilder stderr = new();
    private Process? process;
    private bool noNode;

    /// <summary>True once a call found that Node is not installed.</summary>
    public bool Missing => noNode;

    /// <summary>The address of a file under wwwroot (for example "js/taskedit.js"), to import from a script.</summary>
    public static string Wwwroot(string relative) => new Uri(WwwrootFiles.FullPath(relative)).AbsoluteUri;

    /// <summary>The address of a file of tests/Autopilot.Web.Tests (for example "js/fakedom.mjs"), found above the test folder.</summary>
    public static string TestFile(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var path = Path.Combine(dir.FullName, "tests", "Autopilot.Web.Tests", relative);
            if (File.Exists(path)) return new Uri(path).AbsoluteUri;
            dir = dir.Parent;
        }

        throw new FileNotFoundException(relative);
    }

    /// <summary>Runs a script and returns what it printed with console.log (lines joined, trimmed), or null without Node.</summary>
    public string? Run(string script)
    {
        lock (gate)
        {
            if (noNode) return null;
            if (!Start()) return null;
            var request = JsonSerializer.Serialize(new { script });
            string? reply;
            try
            {
                process!.StandardInput.WriteLine(request);
                process.StandardInput.Flush();
                var read = process.StandardOutput.ReadLineAsync();
                if (!read.Wait(Timeout))
                {
                    Kill();
                    Assert.Fail($"The Node script did not finish in {Timeout.TotalSeconds:F0} s. Node said: {stderr}");
                }

                reply = read.Result;
            }
            catch (IOException)
            {
                reply = null;
            }

            if (reply is null)
            {
                var error = stderr.ToString();
                Kill();
                Assert.Fail("The shared Node process ended before it answered. " + error);
            }

            using var doc = JsonDocument.Parse(reply!);
            var root = doc.RootElement;
            if (!root.GetProperty("ok").GetBoolean()) Assert.Fail(root.GetProperty("error").GetString());
            return root.GetProperty("out").GetString()!.Trim();
        }
    }

    /// <summary>Runs a script that prints one JSON value and returns it, or null without Node.</summary>
    public JsonElement? RunJson(string script)
    {
        var output = Run(script);
        return output is null ? null : JsonDocument.Parse(output).RootElement.Clone();
    }

    private bool Start()
    {
        if (process is { HasExited: false }) return true;
        process?.Dispose();
        process = null;
        ProcessStartInfo info = new("node")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };
        info.ArgumentList.Add("--input-type=module");
        info.ArgumentList.Add("-e");
        info.ArgumentList.Add(Server);
        Process? started;
        try { started = Process.Start(info); }
        catch (Win32Exception)
        {
            noNode = true;
            return false;
        }

        process = started ?? throw new InvalidOperationException("node did not start");
        stderr.Clear();
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (stderr) stderr.AppendLine(e.Data); };
        process.BeginErrorReadLine();
        return true;
    }

    private void Kill()
    {
        try { process?.Kill(true); }
        catch (InvalidOperationException) { /* already gone */ }
        process?.Dispose();
        process = null;
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (process is null) return;
            try { process.StandardInput.Close(); }
            catch (IOException) { /* ended already */ }
            if (!process.WaitForExit(2000)) Kill();
            else
            {
                process.Dispose();
                process = null;
            }
        }
    }
}
