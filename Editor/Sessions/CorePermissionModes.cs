using System;
using System.Collections.Generic;
using DTech.Parley.Editor.Agents.Claude;

namespace DTech.Parley.Editor.Sessions
{
    internal static class CorePermissionModes
    {
        public static List<PermissionMode> Available(ParleyProfile profile)
        {
            List<PermissionMode> modes = new () { PermissionMode.Default, PermissionMode.AcceptEdits, PermissionMode.Plan };
            if (profile.Kind == ProfileKind.ClaudeCode)
            {
                modes.Add(PermissionMode.Auto);
            }

            if (AllowsBypass(profile))
            {
                modes.Add(PermissionMode.BypassPermissions);
            }

            modes.Add(PermissionMode.DontAsk);
            return modes;
        }

        public static PermissionMode Normalize(PermissionMode mode, ParleyProfile profile) => mode switch
        {
            PermissionMode.Auto when profile.Kind == ProfileKind.ClaudeCode => mode,
            PermissionMode.BypassPermissions when AllowsBypass(profile) => mode,
            PermissionMode.AcceptEdits or PermissionMode.Plan or PermissionMode.DontAsk => mode,
            _ => PermissionMode.Default
        };

        public static global::Parley.Core.PermissionMode ToCore(PermissionMode mode) => mode switch
        {
            PermissionMode.AcceptEdits => global::Parley.Core.PermissionMode.AcceptEdits,
            PermissionMode.Plan => global::Parley.Core.PermissionMode.Plan,
            PermissionMode.Auto => global::Parley.Core.PermissionMode.Auto,
            PermissionMode.BypassPermissions => global::Parley.Core.PermissionMode.BypassPermissions,
            PermissionMode.DontAsk => global::Parley.Core.PermissionMode.DontAsk,
            _ => global::Parley.Core.PermissionMode.Manual
        };

        private static bool AllowsBypass(ParleyProfile profile) => profile.Kind != ProfileKind.ClaudeCode ||
            !ClaudeCodeBackend.IsRestrictedMode(profile.ExtraArguments, Environment.GetEnvironmentVariable("CLAUDE_CODE_RESTRICTED"));
    }
}
