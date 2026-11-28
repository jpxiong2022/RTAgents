using System.Text;
using System.Text.Json;
using RTAgents.Agents;
using RTAgents.Agents.Heuristic;
using RTAgents.Core.Audit;
using RTAgents.Core.Privacy;
using RTAgents.Llm;
using RTAgents.Llm.Providers;
using RTAgents.Orchestration;
using RTAgents.QA;
using RTAgents.Tools;
using RTAgents.Tps.Simulator;

namespace RTAgents.Tests;

public class IdentityVaultTests
{
    private static readonly PatientIdentity Jane = new("00123456", "Jane", "Doe", new DateOnly(1958, 3, 7));

    [Fact]
    public async Task Pseudonym_is_random_stable_per_patient_and_resolvable()
    {
        var vault = new InMemoryIdentityVault();
        var a = await vault.GetOrCreateAsync(Jane);
        var again = await vault.GetOrCreateAsync(Jane with { FirstName = "J." });
        var other = await vault.GetOrCreateAsync(new PatientIdentity("99887766"));

        Assert.Matches("^RT-[0-9A-HJKMNP-TV-Z]{10}$", a.Pseudonym);
        Assert.Equal(a.Pseudonym, again.Pseudonym);                 // same MRN → same pseudonym
        Assert.NotEqual(a.Pseudonym, other.Pseudonym);
        Assert.DoesNotContain("123456", a.Pseudonym);
        Assert.NotEqual(0, a.DateShiftDays);
        Assert.Equal(Jane, (await vault.ResolveAsync(a.Pseudonym))!.Identity);
        Assert.Null(await vault.ResolveAsync("RT-UNKNOWN000"));
    }

    [Fact]
    public async Task Encrypted_vault_persists_and_never_stores_identifiers_in_plain_text()
    {
        var path = Path.Combine(Path.GetTempPath(), $"rtagents-vault-{Guid.NewGuid():N}.bin");
        try
        {
            var key = EncryptedFileIdentityVault.NewKey();
            var entry = await new EncryptedFileIdentityVault(path, key).GetOrCreateAsync(Jane);

            var raw = Encoding.UTF8.GetString(await File.ReadAllBytesAsync(path));
            Assert.DoesNotContain("00123456", raw);
            Assert.DoesNotContain("Doe", raw);

            var reopened = new EncryptedFileIdentityVault(path, key);   // new instance = fresh load from disk
            Assert.Equal(Jane, (await reopened.ResolveAsync(entry.Pseudonym))!.Identity);
            Assert.Equal(entry.Pseudonym, (await reopened.GetOrCreateAsync(Jane)).Pseudonym);

            var wrongKey = new EncryptedFileIdentityVault(path, EncryptedFileIdentityVault.NewKey());
            await Assert.ThrowsAsync<InvalidDataException>(() => wrongKey.ResolveAsync(entry.Pseudonym));
        }
        finally { File.Delete(path); }
    }
}

public class PhiGuardTests
{
    private static readonly PhiGuard Guard =
        PhiGuard.Generic().ForPatient(new PatientIdentity("00123456", "Jane", "Dorsey", new DateOnly(1958, 3, 7)));

    [Theory]
    [InlineData("structure PTV_00123456", "patient MRN")]
    [InlineData("MRN 123456 on file", "patient MRN")]              // leading zeros dropped
    [InlineData("Patient: DORSEY^JANE", "patient name")]               // DICOM person name
    [InlineData("dorsey, jane", "patient name")]
    [InlineData("Mrs Dorsey was simulated", "patient name")]           // last name alone (4+ letters)
    [InlineData("born 03/07/1958", "date of birth")]
    [InlineData("dob 1958-03-07", "date of birth")]
    [InlineData("other patient 87654321", "MRN-like number")]       // generic rule: an MRN we weren't told about
    [InlineData("PTV_87654321", "MRN-like number")]
    public void Finds_identifiers(string text, string kind) => Assert.Equal(kind, Guard.Scan(text)?.Kind);

    [Theory]
    [InlineData("Rx 70 Gy in 28 fx; D95% 69.75 Gy; MU 602")]
    [InlineData("rectum V65Gy 11.71234567 %")]                      // long decimals are not MRNs
    [InlineData("1.2345678e-05")]
    [InlineData("job-7F3K9QW2MD, pseudonym RT-7F3K9QW2MD")]
    [InlineData("Dorseys and Janet are different words")]
    [InlineData("654321")]                                           // 6 digits: below the generic length
    public void Ignores_planning_data(string text) => Assert.Null(Guard.Scan(text));
}

public class PhiGuardHandlerTests
{
    private sealed class RecordingAudit : IAuditSink
    {
        public List<AuditEvent> Events { get; } = [];
        public Task WriteAsync(AuditEvent evt, CancellationToken ct = default) { lock (Events) Events.Add(evt); return Task.CompletedTask; }
    }

    private static AgentDefinition Critic(ModelProfile m) => AgentCatalog.Critic(m) with { ToolNames = ["get_objectives"] };

    [Theory]
    [InlineData(LlmProvider.AzureOpenAI)]
    [InlineData(LlmProvider.Anthropic)]
    public async Task Request_containing_patient_identifier_is_blocked_before_sending(LlmProvider provider)
    {
        var http = new FakeHttpHandler("{}");
        var audit = new RecordingAudit();
        var settings = LlmSettings.Parse("""
            { "providers": { "anthropic": { "apiKey": "k" },
                             "azureOpenAI": { "endpoint": "https://unit-test.openai.azure.com", "apiKey": "k" } } }
            """);
        var guard = PhiGuard.Generic().ForPatient(new PatientIdentity("00123456", "Zoë", "Doe"));
        var (ctx, registry) = ToolTests.Setup();
        var runner = LlmRunnerFactory.Create(settings, registry, audit, guard, "job-test", http);

        var ex = await Assert.ThrowsAnyAsync<Exception>(() =>
            runner.RunAsync(Critic(new ModelProfile(provider, "m")), "Review the plan for Zoë Doe.", ctx));

        var leak = FindInChain<PhiLeakException>(ex);
        Assert.NotNull(leak);
        Assert.Equal("patient name", leak.Kind);
        Assert.DoesNotContain("Doe", leak.Message);                  // the error never repeats the identifier
        Assert.Empty(http.Requests);                                  // nothing reached the "network"
        var blocked = Assert.Single(audit.Events.Where(e => e.Kind == "phi.blocked").Take(1));
        Assert.DoesNotContain("Doe", JsonSerializer.Serialize(blocked.Data));
    }

    [Fact]
    public void Json_escapes_cannot_hide_a_name()
    {
        var handler = new PhiGuardHandler(PhiGuard.None.ForPatient(new PatientIdentity("1", "Zoë", "Doe")),
            NullAuditSink.Instance, "job", new FakeHttpHandler());
        var body = Encoding.UTF8.GetBytes("""{"messages":[{"content":"Zoë Doe"}]}""");
        Assert.Equal("patient name", handler.ScanBody(body)?.Kind);
    }

    [Fact]
    public void Provider_generated_ids_are_not_scanned()
    {
        var handler = new PhiGuardHandler(PhiGuard.Generic(), NullAuditSink.Instance, "job", new FakeHttpHandler());
        var body = Encoding.UTF8.GetBytes("""{"tool_use_id":"toolu_0123456789","content":"ok"}""");
        Assert.Null(handler.ScanBody(body));
    }

    [Fact]
    public async Task Full_simulated_plan_data_passes_the_generic_guard()
    {
        // Everything agents see comes from this context; a false positive here would block every real run.
        var workflow = new PlanningWorkflow(HeuristicAgentSet.Create(ToolRegistry.CreateDefault()), TestData.Protocols(),
            new QaEngine(), new AutoApproveGate(), NullAuditSink.Instance, new WorkflowOptions(MaxOptimizations: 12));
        await using var tps = new SimulatorTpsSession(SimulatedCase.Prostate("job-" + Pseudonyms.New()[3..]));
        var result = await workflow.RunAsync(tps);

        var handler = new PhiGuardHandler(PhiGuard.Generic(), NullAuditSink.Instance, "job", new FakeHttpHandler());
        var json = JsonSerializer.SerializeToUtf8Bytes(result.Context, RtJsonOptions);
        Assert.Null(handler.ScanBody(json));
        Assert.Null(PhiGuard.Generic().Scan(result.ReportMarkdown));
    }

    private static readonly JsonSerializerOptions RtJsonOptions = new(JsonSerializerDefaults.Web);

    private static T? FindInChain<T>(Exception? e) where T : Exception
    {
        for (; e is not null; e = e.InnerException)
        {
            if (e is T t) return t;
            if (e is AggregateException agg)
                foreach (var inner in agg.InnerExceptions)
                    if (FindInChain<T>(inner) is { } found) return found;
        }
        return null;
    }
}
