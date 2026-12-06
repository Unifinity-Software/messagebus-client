using System.Text.Json.Serialization;

namespace MessageBus.Contracts.Mcp;

/// <summary>Optional catalog features explicitly supported by the service's installed handlers.</summary>
[Flags]
public enum McpCatalogFeatures
{
    /// <summary>No optional service features.</summary>
    [JsonStringEnumMemberName("none")] None = 0,
    /// <summary>Required task verification sends and their request schemas.</summary>
    [JsonStringEnumMemberName("verified-tasks")] VerifiedTasks = 1,
    /// <summary>Reserved for task retargeting integration.</summary>
    [JsonStringEnumMemberName("retarget")] Retarget = 2,
    /// <summary>Reserved for role proposal integration.</summary>
    [JsonStringEnumMemberName("role-proposals")] RoleProposals = 4,
    /// <summary>Local workflow and job tools.</summary>
    [JsonStringEnumMemberName("workflows")] Workflows = 8,
    /// <summary>Workspace rule book search and proposals.</summary>
    [JsonStringEnumMemberName("rules")] Rules = 16,
    /// <summary>Software factories: <c>list_factories</c>.</summary>
    [JsonStringEnumMemberName("factories")] Factories = 32,
    /// <summary>Signed control of a workflow job's restart action.</summary>
    [JsonStringEnumMemberName("signed-job-restart")] SignedJobRestart = 64,
    /// <summary>Job artifacts (<c>jobArtifactsV1</c>): the artifact tools, <c>send</c>'s <c>jobId</c> and <c>settle</c>'s <c>artifact</c>.</summary>
    [JsonStringEnumMemberName("job-artifacts")] JobArtifacts = 128,
    /// <summary>Step conversations (<c>stepConversationsV1</c>): the <c>reply</c> tool.</summary>
    [JsonStringEnumMemberName("step-conversations")] StepConversations = 256,
}
