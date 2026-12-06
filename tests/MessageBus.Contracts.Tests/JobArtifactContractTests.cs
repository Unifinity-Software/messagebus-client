using Xunit;
using System.Text.Json;
using System.Text.Json.Nodes;
using MessageBus.Contracts.Http;
using MessageBus.Contracts.Json;
using MessageBus.Contracts.Machines;
using MessageBus.Contracts.Mcp;
using MessageBus.Contracts.Messaging;

namespace MessageBus.Contracts.Tests;

/// <summary>
/// Job artifacts are checked twice, by the runner before it uploads and by the service before it stores, from this one
/// validator; and the dashboard reads the same JSON. These tests pin the wire names and the refusals both sides rely on.
/// </summary>
public class JobArtifactContractTests
{
    [Fact]
    public void Artifact_shapes_use_their_published_wire_names()
    {
        // docs/protocol.md "Job artifacts" publishes these literal names; the service and dashboard read them.
        Assert.Equal("jobArtifactsV1", WorkflowCapabilities.JobArtifacts);
        Assert.Equal("stepConversationsV1", WorkflowCapabilities.StepConversations);
        Assert.Equal("artifacts-v1", CapabilityNames.JobArtifactsV1);
        Assert.Equal("conversations-v1", CapabilityNames.StepConversationsV1);
        Assert.Equal("X-Mbus-Delivery", MbusHeaders.Delivery);
        Assert.Equal("needs-input", StepOutcomes.NeedsInput);
        Assert.Equal("artifact", RefKinds.Artifact);

        var view = MessageBusJson.Deserialize<JobArtifactView>("""
            {"artifact":{"id":"art_2","jobId":"job_1","stepId":"review","round":2,"attempt":1,"kind":"review","title":"Review",
              "createdAt":"2026-12-01T00:00:00Z","createdBy":{"kind":"agent","agentId":"agt_1","name":"Reviewer"},
              "data":{"verdict":"changes-needed","previousReview":"art_1",
                "findings":[{"id":"F2","file":"a.cs","line":3,"severity":"blocking","title":"t","detail":"d","carriesFrom":"F1"}],
                "resolved":[{"findingRef":"F1","disposition":"wont-fix-accepted"}]},
              "files":[{"exhibitId":"exh_1","name":"a.png","mediaType":"image/png","size":1,"sha256":"ab"}],"sha256":"cd","origin":"structured"},
             "items":{"F2":{"status":"wont-fix-proposed","note":"Out of scope.","by":{"kind":"agent","name":"Fixer"},"at":"2026-12-01T00:00:00Z"}},
             "etag":"W/\"1\""}
            """)!;
        Assert.Equal(1, view.Artifact.Schema);
        Assert.Equal("exh_1", Assert.Single(view.Artifact.Files).ExhibitId);
        Assert.Equal(ItemStatuses.WontFixProposed, view.Items["F2"].Status);
        var review = MessageBusJson.Deserialize<ReviewData>(view.Artifact.Data!.Value.GetRawText())!;
        Assert.Equal(("F2", "F1"), (Assert.Single(review.Findings).Id, review.Findings[0].CarriesFrom));
        Assert.Equal(ResolutionDispositions.WontFixAccepted, Assert.Single(review.Resolved).Disposition);

        var design = MessageBusJson.Deserialize<DesignData>("""
            {"body":"# D","decisions":[{"title":"t","choice":"c","why":"w"}],
             "openQuestions":[{"id":"Q1","question":"q","recommendation":"r","answer":"a","answeredBy":"Ada"}],
             "tasks":[{"id":"T1","title":"t","dependsOn":[]}],"addresses":["F1"]}
            """)!;
        Assert.Equal("Ada", Assert.Single(design.OpenQuestions).AnsweredBy);
        Assert.Equal(3, MessageBusJson.Deserialize<TestReportData>("""{"passed":3,"failed":0,"skipped":0}""")!.Passed);
        Assert.Equal(["T1"], MessageBusJson.Deserialize<PlanData>("""{"tasks":[{"id":"T2","title":"t","dependsOn":["T1"]}]}""")!.Tasks[0].DependsOn);
        Assert.Equal("# Notes", MessageBusJson.Deserialize<DocumentData>("""{"body":"# Notes"}""")!.Body);

        var list = MessageBusJson.Deserialize<JobArtifactList>("""
            {"artifacts":[{"id":"art_1","kind":"plan","title":"Plan","createdAt":"2026-12-01T00:00:00Z","createdBy":{"kind":"service","name":"messagebus.ai"},
              "supersededBy":"art_3","facts":{"tasks":3,"tasksDone":1,"openBlockers":0}}]}
            """)!;
        Assert.Equal(("art_3", 1), (list.Artifacts[0].SupersededBy, list.Artifacts[0].Facts!.TasksDone));
        Assert.Equal("""{"items":[{"id":"F1","status":"fixed","fixedIn":"abc"}]}""", MessageBusJson.Serialize(new UpdateArtifactItemsRequest
            { Items = [new ItemUpdate { Id = "F1", Status = ItemStatuses.Fixed, FixedIn = "abc" }] }));

        var context = MessageBusJson.Deserialize<StepContext>("""
            {"jobId":"job_1","stepId":"fix","stepName":"Fix","round":1,"allowedOutcomes":["done","needs-input"],
             "inputs":[{"fromStep":"review","threadId":"thr_1","what":"artifact","artifactId":"art_2"}],
             "requiredArtifacts":["review"],"verdictOutcomes":{"approved":"approved","changesNeeded":"changes-needed"},
             "closeFindings":"blocking","maxInputRounds":10}
            """)!;
        Assert.Equal((StepInputKinds.Artifact, "art_2"), (Assert.Single(context.Inputs).What, context.Inputs[0].ArtifactId));
        Assert.Equal(("changes-needed", CloseFindingsModes.Blocking, 10), (context.VerdictOutcomes!.ChangesNeeded, context.CloseFindings, context.MaxInputRounds));
        Assert.Equal("job_1", JsonNode.Parse(MessageBusJson.Serialize(new SendInput
            { To = new RoleTarget { Role = "developer" }, Type = "task.implement", JobId = "job_1" }))!["jobId"]!.GetValue<string>());

        var turn = Assert.Single(MessageBusJson.Deserialize<ConversationTurnList>("""
            {"turns":[{"id":"turn_1","stepId":"design","author":{"kind":"person","subjectId":"s","name":"Ada"},"text":"Use UTC.",
             "createdAt":"2026-12-01T00:00:00Z","attempt":2,"artifactRefs":["art_1"]}]}
            """)!.Turns);
        Assert.Equal((ArtifactAuthorKinds.Person, "art_1"), (turn.Author.Kind, Assert.Single(turn.ArtifactRefs)));
    }

    [Fact]
    public void Valid_artifacts_of_every_kind_pass_including_data_sent_as_a_string()
    {
        Assert.Empty(Check(JobArtifactKinds.Review, """{"verdict":"approved","findings":[{"id":"F1","severity":"nit","title":"t","detail":"d"}]}"""));
        Assert.Empty(Check(JobArtifactKinds.Design, """{"body":"# D","openQuestions":[{"id":"Q1","question":"q","recommendation":"r"}],"tasks":[{"id":"T1","title":"t"}]}"""));
        Assert.Empty(Check(JobArtifactKinds.Plan, """{"tasks":[{"id":"T1","title":"a"},{"id":"T2","title":"b","dependsOn":["T1"]}]}"""));
        Assert.Empty(Check(JobArtifactKinds.TestReport, """{"passed":"3","failed":0,"skipped":0,"commands":[{"command":"dotnet test","exitCode":0}]}"""));
        Assert.Empty(Check(JobArtifactKinds.Document, """{"body":"Notes"}"""));
        Assert.Empty(Check(JobArtifactKinds.Design, """{"body":"Prose."}""", origin: ArtifactOrigins.Prose));
        // Some agents can only pass strings through MCP: a string holding the object is accepted.
        Assert.Empty(Check(JobArtifactKinds.Plan, JsonSerializer.Serialize("""{"tasks":[{"id":"T1","title":"a"}]}""")));
        Assert.Empty(JobArtifactSchemas.Validate(new CreateJobArtifactRequest
        { Kind = JobArtifactKinds.Document, Title = "Screens", Files = [new ArtifactFileAttach { ExhibitId = "exh_1" }] }));
    }

    public static TheoryData<string, string, string?, string> Refusals => new()
    {
        { "change", """{"body":"x"}""", null, "kind" },
        { JobArtifactKinds.Review, """{"findings":[]}""", null, "data.verdict" },
        { JobArtifactKinds.Review, """{"verdict":"approved","findings":[{"id":"F1","severity":"nit","title":"t","detail":"d"},{"id":"F2","severity":"major","title":"t","detail":"d"}]}""", null, "data.findings[1].severity" },
        { JobArtifactKinds.Review, """{"verdict":"approved","findings":[{"id":"F1","severity":"nit","title":"t","detail":"d"},{"id":"F1","severity":"nit","title":"t","detail":"d"}]}""", null, "data.findings[1].id" },
        { JobArtifactKinds.Review, Findings(JobArtifactSchemas.MaxListItems + 1), null, "data.findings" },
        { JobArtifactKinds.Review, """{"verdict":"approved"}""", ArtifactOrigins.Prose, "origin" },
        { JobArtifactKinds.Plan, """{"tasks":[{"id":"T1","title":"a","dependsOn":["T9"]}]}""", null, "data.tasks[0].dependsOn[0]" },
        { JobArtifactKinds.Plan, """{"tasks":[]}""", null, "data.tasks" },
        { JobArtifactKinds.Design, """{"body":"x","openQuestions":[{"id":"Q1","question":"q"}]}""", null, "data.openQuestions[0].recommendation" },
        { JobArtifactKinds.TestReport, """{"passed":-1,"failed":0,"skipped":0}""", null, "data.passed" },
        { JobArtifactKinds.Document, """{}""", null, "data.body" },
        { JobArtifactKinds.Design, "\"not json\"", null, "data" },
        { JobArtifactKinds.Document, $$"""{"body":"{{new string('x', JobArtifactSchemas.MaxDataBytes)}}"}""", null, "data" },
    };

    [Theory]
    [MemberData(nameof(Refusals))]
    public void Invalid_artifacts_are_refused_with_the_field_at_fault(string kind, string data, string? origin, string field)
    {
        var errors = Check(kind, data, origin);

        Assert.Contains(errors, e => e.Field == field);
    }

    [Fact]
    public void Agents_can_only_propose_wont_fix_and_must_cite_the_turn_an_answer_came_from()
    {
        var review = Artifact(JobArtifactKinds.Review, """{"verdict":"changes-needed","findings":[{"id":"F1","severity":"blocking","title":"t","detail":"d"}]}""");
        var design = Artifact(JobArtifactKinds.Design, """{"body":"x","openQuestions":[{"id":"Q1","question":"q","recommendation":"r"}]}""");

        Assert.Equal("items[0].status", Single(review, new ItemUpdate { Id = "F1", Status = ItemStatuses.WontFix, Note = "n" }, byPerson: false));
        Assert.Empty(JobArtifactSchemas.ValidateItemUpdates(review, [new ItemUpdate { Id = "F1", Status = ItemStatuses.WontFix }], byPerson: true));
        Assert.Equal("items[0].note", Single(review, new ItemUpdate { Id = "F1", Status = ItemStatuses.WontFixProposed }, byPerson: false));
        Assert.Equal("items[0].id", Single(review, new ItemUpdate { Id = "F7", Status = ItemStatuses.Fixed }, byPerson: false));
        Assert.Equal("items[0].fromTurn", Single(design, new ItemUpdate { Id = "Q1", Status = ItemStatuses.Answered, Answer = "UTC" }, byPerson: false));
        Assert.Empty(JobArtifactSchemas.ValidateItemUpdates(design,
            [new ItemUpdate { Id = "Q1", Status = ItemStatuses.Answered, Answer = "UTC", FromTurn = "turn_1" }], byPerson: false));
    }

    [Fact]
    public void Conversation_turns_are_limited_to_16_KiB()
    {
        Assert.Empty(JobArtifactSchemas.Validate(new AddConversationTurnRequest { Text = new string('x', JobArtifactSchemas.MaxTurnBytes) }));
        Assert.Equal("text", Assert.Single(JobArtifactSchemas.Validate(
            new AddConversationTurnRequest { Text = new string('é', JobArtifactSchemas.MaxTurnBytes / 2 + 1) })).Field);
    }

    private static IReadOnlyList<ArtifactFieldError> Check(string kind, string data, string? origin = null) =>
        JobArtifactSchemas.Validate(new CreateJobArtifactRequest
        { Kind = kind, Title = "Artifact", Data = JsonDocument.Parse(data).RootElement.Clone(), Origin = origin });

    private static JobArtifact Artifact(string kind, string data) => new()
    {
        Id = "art_1", JobId = "job_1", Kind = kind, Title = "Artifact", CreatedAt = DateTimeOffset.UnixEpoch,
        CreatedBy = new ArtifactAuthor { Kind = ArtifactAuthorKinds.Agent, Name = "Agent" }, Data = JsonDocument.Parse(data).RootElement.Clone(),
    };

    private static string Single(JobArtifact artifact, ItemUpdate update, bool byPerson) =>
        Assert.Single(JobArtifactSchemas.ValidateItemUpdates(artifact, [update], byPerson)).Field;

    private static string Findings(int count) => new JsonObject
    {
        ["verdict"] = "changes-needed",
        ["findings"] = new JsonArray([.. Enumerable.Range(1, count).Select(i => (JsonNode)new JsonObject
            { ["id"] = $"F{i}", ["severity"] = "nit", ["title"] = "t", ["detail"] = "d" })]),
    }.ToJsonString();
}
