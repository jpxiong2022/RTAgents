namespace RTAgents.Agents;

/// <summary>
/// JSON Schemas for each agent's final answer (structured outputs). Keep in sync with the records in
/// RTAgents.Core.Contracts. Every object: all properties required, additionalProperties false.
/// </summary>
public static class AgentSchemas
{
    public const string CaseSummary = """
        {"type":"object","properties":{
          "structureMappings":{"type":"array","items":{"type":"object","properties":{
              "sourceName":{"type":"string"},
              "standardName":{"type":"string"},
              "role":{"type":"string","enum":["Target","Organ","External","Helper"]},
              "confidence":{"type":"number"}},
            "required":["sourceName","standardName","role","confidence"],"additionalProperties":false}},
          "issues":{"type":"array","items":{"type":"string"}},
          "readyForPlanning":{"type":"boolean"}},
         "required":["structureMappings","issues","readyForPlanning"],"additionalProperties":false}
        """;

    public const string ProtocolSelection = """
        {"type":"object","properties":{
          "protocolId":{"type":"string"},
          "rationale":{"type":"string"},
          "warnings":{"type":"array","items":{"type":"string"}}},
         "required":["protocolId","rationale","warnings"],"additionalProperties":false}
        """;

    public const string SetupResult = """
        {"type":"object","properties":{
          "summary":{"type":"string"},
          "actions":{"type":"array","items":{"type":"string"}}},
         "required":["summary","actions"],"additionalProperties":false}
        """;

    public const string OptimizationResult = """
        {"type":"object","properties":{
          "summary":{"type":"string"},
          "tradeOffs":{"type":"array","items":{"type":"object","properties":{
              "sacrificed":{"type":"string"},
              "inFavorOf":{"type":"string"},
              "reason":{"type":"string"}},
            "required":["sacrificed","inFavorOf","reason"],"additionalProperties":false}},
          "unresolvedGoalIds":{"type":"array","items":{"type":"string"}}},
         "required":["summary","tradeOffs","unresolvedGoalIds"],"additionalProperties":false}
        """;

    public const string PlanAnswer = """
        {"type":"object","properties":{
          "answer":{"type":"string"},
          "referencedIterations":{"type":"array","items":{"type":"integer"}},
          "suggestedChangeRequest":{"type":["string","null"]}},
         "required":["answer","referencedIterations","suggestedChangeRequest"],"additionalProperties":false}
        """;

    public const string Critique = """
        {"type":"object","properties":{
          "verdict":{"type":"string","enum":["Accept","Revise"]},
          "summary":{"type":"string"},
          "suggestions":{"type":"array","items":{"type":"object","properties":{
              "structureId":{"type":"string"},
              "suggestion":{"type":"string"},
              "expectedImpact":{"type":"string"}},
            "required":["structureId","suggestion","expectedImpact"],"additionalProperties":false}}},
         "required":["verdict","summary","suggestions"],"additionalProperties":false}
        """;

    public const string PlanReport = """
        {"type":"object","properties":{"markdown":{"type":"string"}},
         "required":["markdown"],"additionalProperties":false}
        """;
}
