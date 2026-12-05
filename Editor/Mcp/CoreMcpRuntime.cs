using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using DTech.Parley.Editor.Agents;
using DTech.Parley.Editor.Secrets;
using DTech.Parley.Editor.Sessions;
using Newtonsoft.Json.Linq;
using Parley.Core;
using Parley.Core.Mcp;
using PortableHub = Parley.Core.Mcp.McpHub;

namespace DTech.Parley.Editor.Mcp
{
    internal sealed class CoreMcpRuntime
    {
        private static readonly HttpMessageInvoker Http = new (new HttpClientHandler { AllowAutoRedirect = false });
        private readonly string _root;
        private readonly string _global;
        private readonly CoreSessionHost _host;
        private McpConfiguration _configuration = new ();
        private PortableHub _hub;
        private bool? _allowFiles;

        public CoreMcpRuntime(string root, CoreSessionHost host)
        {
            _root = root;
            _host = host;
            _global = Path.Combine(ProjectPaths.HomeFolder, ".parley", "mcp.json");
        }

        public IReadOnlyList<ToolDefinition> Tools => _hub?.Tools ?? Array.Empty<ToolDefinition>();

        public IReadOnlyList<McpServerStatus> Statuses => _hub?.Statuses.Select(status => new McpServerStatus
        {
            Name = status.Name,
            State = status.State switch
            {
                McpServerState.Ready => McpConnectionState.Connected,
                McpServerState.Connecting => McpConnectionState.Pending,
                McpServerState.Failed => McpConnectionState.Failed,
                _ => McpConnectionState.Disabled
            },
            Error = status.Code
        }).ToArray() ?? Array.Empty<McpServerStatus>();

        public void SetConfiguration(McpConfiguration configuration) => _configuration = configuration;

        public async Task RefreshAsync(PermissionMode mode, CancellationToken token)
        {
            await DisposeAsync();
            string local = Path.Combine(_root, ".parley", "mcp.json");
            if (!_allowFiles.HasValue && (File.Exists(local) || File.Exists(_global)))
            {
                PendingRequest request = new ()
                {
                    Id = Guid.NewGuid().ToString("N"),
                    ToolName = "ConnectMcpServers",
                    Description = "Allow this chat to start MCP servers defined in project and global Parley configuration?",
                    Input = new JObject { ["project"] = local, ["global"] = _global }
                };
                Decision decision = await _host.AskAsync(request, token);
                _allowFiles = decision.Allow;
            }

            CoreSecretStore secrets = new (SecretStores.Default);
            CoreMcpConfiguration source = new (_configuration, secrets, (_root, _global, _allowFiles == true));
            global::Parley.Core.Mcp.McpConfiguration configuration = await source.LoadAsync(_root, token);
            if (configuration.ServerNames.Count == 0)
            {
                return;
            }

            McpTransportFactory factory = new (new CoreProcessRunner(), Http);
            McpActivation activation = new (_root, source, factory)
            {
                Mode = CorePermissionModes.ToCore(mode),
                EnvironmentVariableComparer = CommandLine.IsWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal
            };
            _hub = await PortableHub.ActivateAsync(configuration, activation, token);
        }

        public bool ValidateArguments(ToolCall call) => _hub?.ValidateArguments(call) == true;

        public ValueTask<ToolCompleted> ExecuteAsync(BoundedToolInvocation invocation, CancellationToken token) =>
            _hub == null
                ? new ValueTask<ToolCompleted>(new ToolCompleted(invocation.Call.Id, "The MCP tool is unavailable.", true))
                : _hub.ExecuteAsync(invocation, token);

        public async ValueTask DisposeAsync()
        {
            PortableHub hub = _hub;
            _hub = null;
            if (hub != null)
            {
                await hub.DisposeAsync();
            }
        }
    }
}
