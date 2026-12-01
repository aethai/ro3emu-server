using System.Text;
using KeraLua;

namespace Ro3Emu.DataExport;

/// <summary>
/// Exports the client's Lua config tables to JSON by running the decoded bytecode (<see cref="LuaChunkDecoder"/>
/// output, standard Lua 5.4) in a real Lua 5.4 VM.
/// DataConfig modules return {m_kValues = {key -> row}, m_kCount}; each row only holds the fields that differ from a
/// shared default row reachable through its metatable's __index. The export merges defaults into every row.
/// </summary>
public sealed class LuaConfigExporter : IDisposable
{
    private readonly Lua _lua;
    private readonly string _root;
    private readonly int _export;

    /// <param name="luacRoot">The decoded tree (LuaDecode output).</param>
    public LuaConfigExporter(string luacRoot)
    {
        _root = Path.GetFullPath(luacRoot);
        _lua = new Lua(openLibs: false);
        _lua.Encoding = Encoding.UTF8; // Chinese names in the scene-editor tables
        _lua.OpenLibs();

        // require() in the client resolves lower-case module names by file name anywhere in the tree. The paths go in
        // through the stack, never into Lua source: a file name is the client's, not ours.
        _lua.NewTable();
        foreach (var file in Directory.EnumerateFiles(_root, "*.luac", SearchOption.AllDirectories))
        {
            _lua.PushString(file);
            _lua.SetField(-2, Path.GetFileNameWithoutExtension(file).ToLowerInvariant());
        }
        _lua.SetGlobal("MODULES");
        Run(Driver, "driver");

        // The chunks run in this VM's globals; keep export where they cannot replace it.
        _lua.GetGlobal("export");
        _export = _lua.Ref(LuaRegistry.Index);
        _lua.PushNil();
        _lua.SetGlobal("export");
    }

    /// <summary>
    /// Exports every module of <paramref name="moduleDirs"/> (relative to the root: a folder of .luac files or one
    /// file) to &lt;outDir&gt;/&lt;module&gt;.json.
    /// </summary>
    public (int Ok, int Failed) ExportDirs(string outDir, IEnumerable<string> moduleDirs, Action<string>? error = null, Action<int, int>? progress = null)
    {
        Directory.CreateDirectory(outDir);
        var files = moduleDirs.SelectMany(dir =>
        {
            var target = Path.Combine(_root, dir.Replace('\\', Path.DirectorySeparatorChar));
            return File.Exists(target) ? [target] : Directory.EnumerateFiles(target, "*.luac");
        }).ToList();
        int ok = 0, failed = 0;
        foreach (var file in files)
        {
            var name = Path.GetFileNameWithoutExtension(file);
            if (TryExport(file, out var json, out var message))
            {
                File.WriteAllText(Path.Combine(outDir, name + ".json"), json, new UTF8Encoding(false));
                ok++;
            }
            else
            {
                failed++;
                error?.Invoke($"{name}: {message}");
            }
            progress?.Invoke(ok + failed, files.Count);
        }
        return (ok, failed);
    }

    /// <summary>Runs one module and returns its table as JSON.</summary>
    public bool TryExport(string file, out string json, out string message)
    {
        _lua.RawGetInteger(LuaRegistry.Index, _export);
        _lua.PushString(file);
        if (_lua.PCall(1, 1, 0) != LuaStatus.OK)
        {
            message = _lua.ToString(-1);
            json = "";
            _lua.Pop(1);
            return false;
        }
        json = _lua.ToString(-1);
        message = "";
        _lua.Pop(1);
        return true;
    }

    public void Dispose() => _lua.Dispose();

    private void Run(string code, string chunkName)
    {
        if (_lua.LoadString(code, chunkName) != LuaStatus.OK || _lua.PCall(0, 0, 0) != LuaStatus.OK)
            throw new InvalidOperationException(_lua.ToString(-1));
    }

    private const string Driver = """
        local rawAssert = assert
        local rawLoadfile = loadfile
        local MODULES = MODULES
        _G.MODULES = nil

        -- configdefine only supplies metatable helpers for the rows; stub them.
        package.preload["configdefine"] = function()
          return { newIndexFunc = function(t, k, v) rawset(t, k, v) end,
                   pairsFunc = function(t) return next, t, nil end }
        end

        -- Sandbox: keep only preload + our MODULES bytecode loader; strip filesystem/process/C-library escapes.
        local preloadSearcher = package.searchers[1]
        package.searchers = {
          preloadSearcher,
          function(name)
            local path = MODULES[string.lower(name)]
            if not path then return "\n\tno client module " .. name end
            local chunk, err = rawLoadfile(path, "b")
            if not chunk then error(err) end
            return chunk, path
          end,
        }
        package.loadlib = nil
        package.searchpath = nil
        package.path = ""
        package.cpath = ""
        -- require returns package.loaded entries before any searcher runs, so the libraries go from there too.
        package.loaded.os = nil
        package.loaded.io = nil
        package.loaded.debug = nil
        package.loaded.coroutine = nil
        os = nil
        io = nil
        debug = nil
        coroutine = nil
        dofile = nil
        loadfile = nil
        -- load and string.dump would hand bytecode built at run time to the VM; collectgarbage can stop the collector.
        load = nil
        string.dump = nil
        collectgarbage = nil

        local function isArray(t)
          local n = 0
          for k in next, t do
            if math.type(k) ~= "integer" or k < 1 then return false end
            n = n + 1
          end
          for i = 1, n do if rawget(t, i) == nil then return false end end
          return true, n
        end

        local escapes = { ['"'] = '\\"', ['\\'] = '\\\\', ['\b'] = '\\b', ['\f'] = '\\f', ['\n'] = '\\n', ['\r'] = '\\r', ['\t'] = '\\t' }
        local function encode(v, out, depth)
          local t = type(v)
          if t == "nil" then out[#out + 1] = "null"
          elseif t == "boolean" then out[#out + 1] = tostring(v)
          elseif t == "number" then
            if v ~= v or v == math.huge or v == -math.huge then out[#out + 1] = "null"
            elseif math.type(v) == "integer" then out[#out + 1] = string.format("%d", v)
            else out[#out + 1] = string.format("%.17g", v) end
          elseif t == "string" then
            out[#out + 1] = '"' .. v:gsub('[%c"\\]', function(c) return escapes[c] or string.format("\\u%04x", c:byte()) end) .. '"'
          elseif t == "table" then
            if depth > 40 then out[#out + 1] = "null"; return end
            local array, n = isArray(v)
            if array and n > 0 then
              out[#out + 1] = "["
              for i = 1, n do
                if i > 1 then out[#out + 1] = "," end
                encode(rawget(v, i), out, depth + 1)
              end
              out[#out + 1] = "]"
            else
              local keys = {}
              for k in next, v do
                if type(k) == "string" or type(k) == "number" then keys[#keys + 1] = k end
              end
              table.sort(keys, function(a, b)
                if type(a) == type(b) then return a < b end
                return type(a) == "number"
              end)
              out[#out + 1] = "{"
              local first = true
              for _, k in ipairs(keys) do
                local val = rawget(v, k)
                if type(val) ~= "function" and type(val) ~= "userdata" and type(val) ~= "thread" then
                  if not first then out[#out + 1] = "," end
                  first = false
                  encode(tostring(k), out, depth + 1)
                  out[#out + 1] = ":"
                  encode(val, out, depth + 1)
                end
              end
              out[#out + 1] = "}"
            end
          else out[#out + 1] = "null" end
        end

        -- A row with its metatable's default row merged in (fields of the row win).
        local function merged(row)
          if type(row) ~= "table" then return row end
          local result = {}
          local mt = getmetatable(row)
          if mt and type(rawget(mt, "__index")) == "function" and rawget(mt, "__pairs") then
            for k, v in pairs(row) do result[k] = v end
            return result
          end
          local defaults = mt and rawget(mt, "__index")
          if type(defaults) == "table" then for k, v in next, defaults do result[k] = v end end
          for k, v in next, row do result[k] = v end
          return result
        end

        function export(path)
          local chunk = rawAssert(rawLoadfile(path, "b"))
          local t = chunk()
          local data = t
          if type(t) == "table" and type(rawget(t, "m_kValues")) == "table" then
            data = {}
            for k, row in next, rawget(t, "m_kValues") do
              -- A grouped table keys a plain list of rows, and the defaults hang on each inner row.
              if type(row) == "table" and getmetatable(row) == nil then
                local rows = {}
                for i, inner in next, row do rows[i] = merged(inner) end
                data[k] = rows
              else
                data[k] = merged(row)
              end
            end
          end
          local out = {}
          encode(data, out, 0)
          return table.concat(out)
        end
        """;
}
