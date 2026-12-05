using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Parley.Core;

namespace DTech.Parley.Editor.Mcp
{
    internal sealed class CoreMcpConfiguration : IFileSystem, global::Parley.Core.ISecretStore
    {
        private readonly CoreFileSystem _files = new ();
        private readonly global::Parley.Core.ISecretStore _secrets;
        private readonly Dictionary<string, string> _values = new (StringComparer.Ordinal);
        private readonly JObject _global;
        private readonly string _projectPath;
        private readonly string _mappedGlobalPath;
        private readonly bool _externalEnabled;
        private readonly HashSet<string> _disabled;

        public CoreMcpConfiguration(McpConfiguration configuration, global::Parley.Core.ISecretStore secrets,
            (string Root, string GlobalPath, bool EnableFiles) paths)
        {
            _secrets = secrets;
            _projectPath = Path.Combine(paths.Root, ".parley", "mcp.json");
            _mappedGlobalPath = Path.Combine(paths.Root, ".parley", "unity-mcp-overlay.json");
            _externalEnabled = paths.EnableFiles;
            _disabled = configuration.DisabledExternal;
            JObject entries = _externalEnabled && File.Exists(paths.GlobalPath) ? ParseFile(paths.GlobalPath) : new JObject();
            RemoveDisabled(entries);
            for (int i = 0; i < configuration.Servers.Count; i++)
            {
                McpServerLaunch server = configuration.Servers[i];
                entries[server.Name] = CreateEntry(server);
            }

            _global = new JObject { ["mcpServers"] = entries };
        }

        public string GetFullPath(string path, string basePath) => _files.GetFullPath(path, basePath);

        public ValueTask<Stream> OpenAsync(FileOpenRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (request.Path == _mappedGlobalPath)
            {
                return StreamOf(_global);
            }

            if (request.Path == _projectPath)
            {
                if (!_externalEnabled)
                {
                    return StreamOf(new JObject { ["mcpServers"] = new JObject() });
                }

                if (File.Exists(request.Path))
                {
                    JObject servers = ParseFile(request.Path);
                    RemoveDisabled(servers);
                    return StreamOf(new JObject { ["mcpServers"] = servers });
                }
            }

            return _files.OpenAsync(request, cancellationToken);
        }

        public ValueTask<global::Parley.Core.Mcp.McpConfiguration> LoadAsync(string root, CancellationToken token)
        {
            global::Parley.Core.Mcp.McpConfigurationPaths paths = new (root, root) { GlobalConfiguration = _mappedGlobalPath };
            Task<global::Parley.Core.Mcp.McpConfiguration> load = global::Parley.Core.Mcp.McpConfiguration.LoadAsync(this, paths, token);
            return new ValueTask<global::Parley.Core.Mcp.McpConfiguration>(load);
        }

        public ValueTask<string> GetAsync(string key, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return _values.TryGetValue(key, out string value) ? new ValueTask<string>(value) : _secrets.GetAsync(key, cancellationToken);
        }

        public ValueTask SetAsync(string key, string value, CancellationToken cancellationToken) =>
            _secrets.SetAsync(key, value, cancellationToken);

        public ValueTask DeleteAsync(string key, CancellationToken cancellationToken) =>
            _secrets.DeleteAsync(key, cancellationToken);

        private static JObject ParseFile(string path)
        {
            using StreamReader stream = File.OpenText(path);
            using JsonTextReader reader = new (stream) { DateParseHandling = DateParseHandling.None };
            JsonLoadSettings settings = new () { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error };
            JObject document = JObject.Load(reader, settings);
            if (document.Count != 1 || !(document["mcpServers"] is JObject properties) || reader.Read())
            {
                throw new AgentBackendException("mcp_configuration_invalid", "An MCP configuration could not be read.");
            }

            return properties;
        }

        private static ValueTask<Stream> StreamOf(JObject document)
        {
            string json = document.ToString(Formatting.None);
            byte[] bytes = Encoding.UTF8.GetBytes(json);
            Stream stream = new MemoryStream(bytes, false);
            return new ValueTask<Stream>(stream);
        }

        private void RemoveDisabled(JObject entries)
        {
            foreach (string name in _disabled)
            {
                entries.Remove(name);
            }
        }

        private JObject CreateEntry(McpServerLaunch server)
        {
            JObject entry = new ();
            Dictionary<string, string> variables;
            string variableField;
            if (server.Transport == McpTransport.Stdio)
            {
                entry["transport"] = "stdio";
                entry["command"] = server.Command;
                entry["args"] = new JArray(server.Arguments);
                variables = server.Environment;
                variableField = "env";
            }
            else
            {
                entry["transport"] = "http";
                entry["url"] = server.Url;
                variables = server.Headers;
                variableField = "headers";
            }

            JObject resolved = new ();
            foreach (var variable in variables)
            {
                if (string.IsNullOrEmpty(variable.Value))
                {
                    resolved[variable.Key] = string.Empty;
                    continue;
                }

                string reference = "unity-mcp/" + Guid.NewGuid().ToString("N");
                _values.Add(reference, variable.Value);
                resolved[variable.Key] = new JObject { ["secretRef"] = reference };
            }

            entry[variableField] = resolved;
            return entry;
        }
    }
}
