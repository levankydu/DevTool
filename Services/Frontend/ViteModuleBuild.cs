using System.Text;
using System.Text.RegularExpressions;

namespace PathwayDevTool.Services.Frontend;

/// <summary>
/// Building only some modules of a frontend app. The apps' Vite configs make one entry of every <c>src/&lt;module&gt;/app.ts</c>
/// and the Vite CLI has no option to filter entries, so a build of selected modules runs the app's own <c>build</c> script
/// with <c>--config</c> pointing at a generated config. That config imports the app's own one and deletes the entries that
/// were not selected (names in <see cref="ModulesVariable"/>). It lives under <c>node_modules/.cache</c>, which git ignores:
/// nothing in the app's sources is changed.
/// </summary>
public static partial class ViteModuleBuild
{
    /// <summary>Environment variable of the build process: the selected entry names, separated by <c>;</c>.</summary>
    public const string ModulesVariable = "PATHWAY_FE_MODULES";

    /// <summary>The generated config, relative to the app folder (forward slashes: it goes on a command line).</summary>
    public const string ConfigRelativePath = "node_modules/.cache/pathway-devtool/vite.modules.config.mjs";

    // The order Vite itself looks for a config file in.
    private static readonly string[] ConfigFileNames =
        ["vite.config.js", "vite.config.mjs", "vite.config.ts", "vite.config.cjs", "vite.config.mts", "vite.config.cts"];

    private static readonly string[] EntryFileNames = ["app.ts", "app.js"];

    public sealed record Support(string ConfigFile, List<string> Modules, bool HasFixedChunkNames);

    /// <summary>
    /// The modules of the app in <paramref name="appPath"/>, or null when it cannot be built module by module: no Vite
    /// config, fewer than two modules, or a <c>build</c> script that does not end in a plain <c>vite build</c> (the config
    /// is appended to the script through <c>npm run build -- --config …</c>, which reaches its last command only).
    /// </summary>
    public static Support? Detect(string appPath, string? buildScript)
    {
        try
        {
            if (!ScriptTakesConfig(buildScript)) return null;

            var configFile = ConfigFileNames.FirstOrDefault(name => File.Exists(Path.Combine(appPath, name)));
            if (configFile == null) return null;

            var modules = FindModules(Path.Combine(appPath, "src"));
            if (modules.Count < 2) return null;

            return new Support(configFile, modules, HasFixedChunkNames(Path.Combine(appPath, configFile)));
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[ViteModuleBuild] {appPath}: {ex.Message}");
            return null;
        }
    }

    /// <summary>The last command of the script is <c>vite build</c> and does not choose a config file itself.</summary>
    internal static bool ScriptTakesConfig(string? buildScript)
    {
        if (string.IsNullOrWhiteSpace(buildScript)) return false;

        var args = buildScript.Split("&&")[^1].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (args.Length < 2 || args[0] != "vite" || args[1] != "build") return false;

        return !args.Any(a => a == "-c" || a == "--config" || a.StartsWith("--config=", StringComparison.Ordinal));
    }

    /// <summary>
    /// Entry names as the apps' configs build them: <c>&lt;folder&gt;</c> for <c>src/&lt;folder&gt;/app.ts</c> (or
    /// <c>app.js</c>), and <c>&lt;folder&gt;/&lt;sub&gt;</c> for a folder that has no entry of its own but whose sub-folders
    /// have (Inmate's <c>syscon</c>). A name the config does not turn into an entry is reported by the generated config
    /// and skipped, so a mismatch here cannot build the wrong thing.
    /// </summary>
    internal static List<string> FindModules(string srcPath)
    {
        var modules = new List<string>();
        if (!Directory.Exists(srcPath)) return modules;

        foreach (var folder in Directory.GetDirectories(srcPath))
        {
            var name = Path.GetFileName(folder);
            if (HasEntry(folder))
            {
                modules.Add(name);
                continue;
            }

            foreach (var sub in Directory.GetDirectories(folder))
            {
                if (HasEntry(sub)) modules.Add($"{name}/{Path.GetFileName(sub)}");
            }
        }

        modules.Sort(StringComparer.OrdinalIgnoreCase);
        return modules;
    }

    private static bool HasEntry(string folder) => EntryFileNames.Any(file => File.Exists(Path.Combine(folder, file)));

    /// <summary>
    /// True when the config names its shared chunks without a hash (<c>chunkFileNames: 'js/[name]/bundle.js'</c>). A build
    /// of selected modules then overwrites those files with what only the selected modules need, and the modules left
    /// out stop loading until the next full build (seen with Web Inmate: <c>js/common/bundle.js</c> went from 4 MB to
    /// 28 KB with other export names). With hashed names the old chunks simply stay on disk beside the new ones.
    /// </summary>
    internal static bool HasFixedChunkNames(string configPath)
    {
        try
        {
            var match = ChunkFileNames().Match(File.ReadAllText(configPath));
            return match.Success && !match.Groups[1].Value.Contains("[hash", StringComparison.Ordinal);
        }
        catch { return false; }
    }

    [GeneratedRegex("""chunkFileNames\s*:\s*['"`]([^'"`]*)['"`]""")]
    private static partial Regex ChunkFileNames();

    /// <summary>
    /// Writes the generated config for the app (again before every build, so a newer version of the tool replaces an older
    /// file) and returns the path to pass to <c>--config</c>, relative to the app folder.
    /// </summary>
    public static async Task<string> WriteConfigAsync(string appPath, string configFile)
    {
        var path = Path.Combine(appPath, ConfigRelativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        // Three folders up from node_modules/.cache/pathway-devtool is the app folder.
        var content = ConfigTemplate.Replace("__APP_CONFIG__", $"../../../{configFile}", StringComparison.Ordinal);
        await File.WriteAllTextAsync(path, content, new UTF8Encoding(false));
        return ConfigRelativePath;
    }

    public static string JoinModules(IEnumerable<string> modules) => string.Join(';', modules);

    // Checked with Vite 5.4.21 (Staff, Inmate, External). Vite bundles a config file together with its relative imports
    // and gives each bundled file its own __dirname, so the app's config resolves its paths as before. The "config" hook of
    // a plugin runs after the command line was merged in, which is why emptyOutDir = false wins over "--emptyOutDir".
    private const string ConfigTemplate = """
        // Generated by Pathway Dev Tool for a build of selected modules. Rewritten before every such build: do not edit.
        // It loads the app's own Vite config and removes the module entries that were not selected (PATHWAY_FE_MODULES,
        // names separated by ';'). Nothing in the app's sources is changed.
        import { existsSync, readFileSync, writeFileSync } from 'node:fs';
        import { resolve } from 'node:path';
        import appConfig from '__APP_CONFIG__';

        const selected = new Set(
          (process.env.PATHWAY_FE_MODULES ?? '').split(';').map((name) => name.trim()).filter(Boolean)
        );
        const isModuleEntry = (file) => typeof file === 'string' && /[\\/]app\.(ts|js)$/.test(file);

        function pathwayModules() {
          let manifestFile = null;
          let previousManifest = null;

          return {
            name: 'pathway-devtool-modules',
            enforce: 'post',

            config(config) {
              if (selected.size === 0) throw new Error('[pathway-devtool] PATHWAY_FE_MODULES is empty.');

              const input = config.build?.rollupOptions?.input;
              if (!input || typeof input !== 'object' || Array.isArray(input)) {
                throw new Error(
                  '[pathway-devtool] This Vite config has no named entries (build.rollupOptions.input), so modules cannot be ' +
                    'built one by one. Choose "All modules".'
                );
              }

              // Deleted in place: a returned object would be merged into the config, and a merge cannot remove a key.
              const kept = [];
              for (const [name, file] of Object.entries(input)) {
                if (!isModuleEntry(file)) continue; // shared entries (styles) are always built
                if (selected.has(name)) kept.push(name);
                else delete input[name];
              }

              const missing = [...selected].filter((name) => !kept.includes(name));
              if (missing.length > 0) {
                console.warn(`[pathway-devtool] not an entry of this build, skipped: ${missing.join(', ')}`);
              }
              if (kept.length === 0) throw new Error('[pathway-devtool] None of the selected modules is an entry of this build.');

              // The output of the modules that are not built must stay, whatever the script or the config says.
              config.build.emptyOutDir = false;
              console.log(`[pathway-devtool] building ${kept.length} module(s): ${kept.join(', ')}`);
            },

            configResolved(resolved) {
              const manifest = resolved.build.manifest;
              if (!manifest) return;
              manifestFile = resolve(
                resolved.root,
                resolved.build.outDir,
                typeof manifest === 'string' ? manifest : '.vite/manifest.json'
              );
              try {
                if (existsSync(manifestFile)) previousManifest = JSON.parse(readFileSync(manifestFile, 'utf8'));
              } catch {
                previousManifest = null;
              }
            },

            // The manifest Vite just wrote lists only the modules of this build: put the other modules' entries back.
            writeBundle() {
              if (!manifestFile || !previousManifest || !existsSync(manifestFile)) return;
              try {
                const current = JSON.parse(readFileSync(manifestFile, 'utf8'));
                writeFileSync(manifestFile, JSON.stringify({ ...previousManifest, ...current }, null, 2));
              } catch (error) {
                console.warn(`[pathway-devtool] manifest not merged: ${error.message}`);
              }
            }
          };
        }

        export default async (env) => {
          const config = typeof appConfig === 'function' ? await appConfig(env) : await appConfig;
          return { ...config, plugins: [...(config.plugins ?? []), pathwayModules()] };
        };

        """;
}
