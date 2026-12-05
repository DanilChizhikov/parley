namespace DTech.Parley.Editor.Sessions
{
    internal static class CorePermissionModes
    {
        public static PermissionMode Normalize(PermissionMode mode) => mode switch
        {
            PermissionMode.AcceptEdits => PermissionMode.AcceptEdits,
            PermissionMode.Plan => PermissionMode.Plan,
            _ => PermissionMode.Default
        };

        public static global::Parley.Core.PermissionMode ToCore(PermissionMode mode) => mode switch
        {
            PermissionMode.AcceptEdits => global::Parley.Core.PermissionMode.AcceptEdits,
            PermissionMode.Plan => global::Parley.Core.PermissionMode.Plan,
            _ => global::Parley.Core.PermissionMode.Manual
        };
    }
}
