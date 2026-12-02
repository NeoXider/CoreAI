namespace CoreAI.Ai
{
    /// <summary>
    /// The role a chat surface answers with when nothing names one: the universal <see cref="BuiltInAgentRoleIds.Agent"/>
    /// when the composition has the Lua tools (the <c>lua-builder</c> profile holds a tool), so the default chat can
    /// build and script; <see cref="BuiltInAgentRoleIds.SmartChat"/> otherwise, a talking assistant without world tools.
    /// Read on every call, so the Lua tools a later scope registers change the answer.
    /// </summary>
    public static class DefaultChatRole
    {
        /// <summary>The default chat role of <paramref name="policy"/>; SmartChat without a policy.</summary>
        public static string For(AgentMemoryPolicy policy)
        {
            ToolProfile lua = policy?.GetToolProfile(profileId: BuiltInToolProfileIds.LuaBuilder);
            return lua != null && lua.ToolNames.Count > 0 ? BuiltInAgentRoleIds.Agent : BuiltInAgentRoleIds.SmartChat;
        }
    }
}
