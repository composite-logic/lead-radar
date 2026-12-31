using System.Collections.Generic;

namespace LeadRadar.Core.Playbook;

/// <summary>
/// Built-in Composite Logic production playbook calibrated for AWS FinOps, Production AI Unlock Sprints, and MeterHold.
/// </summary>
public static class DefaultPlaybook
{
    /// <summary>
    /// Creates the default <see cref="RadarPlaybook"/>.
    /// </summary>
    public static RadarPlaybook Create() => new(
        Name: "composite-logic-q1-outbound",
        Version: 1,
        MaxPainScore: 35,
        MaxCoOccurrenceBonus: 15,
        MaxTriangulationBonus: 15,
        MaxIcpFitScore: 25,
        MaxOfferFitScore: 10,
        KeywordRules:
        [
            new KeywordRule(
                Name: "AgentLoopAndSpendCapPain",
                Family: "agent_cost",
                Weight: 18,
                Keywords:
                [
                    "runaway agent", "infinite loop", "agent loop", "tool call loop", "prompt loop",
                    "retry storm", "token spike", "llm bill", "llm cost", "ai bill", "token budget",
                    "cost cap", "spend cap", "budget cap", "ai margin", "unit economics", "cogs"
                ]),
            new KeywordRule(
                Name: "AgentFrameworkStack",
                Family: "ai_agents",
                Weight: 10,
                Keywords:
                [
                    "langgraph", "langchain", "crewai", "autogen", "semantic kernel", "agent runtime",
                    "ai agents", "ai agent", "llm inference", "bedrock", "openai rate limit", "anthropic",
                    "agent guardrails", "mcp server", "tool calling"
                ]),
            new KeywordRule(
                Name: "AwsFinOpsWastePain",
                Family: "aws_finops",
                Weight: 16,
                Keywords:
                [
                    "nat gateway", "dynamodb throttling", "cloudwatch log cost", "cloudwatch logs",
                    "aws bill", "bill shock", "finops", "cloud cost", "cloud spend", "lambda timeout",
                    "lambda concurrency", "lambda cold start", "aws cost", "data transfer cost",
                    "eks cost", "sagemaker cost", "idle ec2", "multi-region failover"
                ]),
            new KeywordRule(
                Name: "AwsCloudStack",
                Family: "aws_stack",
                Weight: 8,
                Keywords:
                [
                    "aws", "amazon bedrock", "aws lambda", "dynamodb", "ecs", "fargate", "eks",
                    "api gateway", "cloudwatch", "step functions", "eventbridge", "terraform", "aws cdk"
                ]),
            new KeywordRule(
                Name: "ActiveBudgetHiring",
                Family: "hiring_budget",
                Weight: 12,
                Keywords:
                [
                    "staff", "principal", "senior", "lead", "platform engineer", "ai engineer",
                    "llm infrastructure", "agent infrastructure", "cloud infrastructure", "finops engineer",
                    "mlops", "site reliability", "founding engineer", "head of platform"
                ]),
            new KeywordRule(
                Name: "OperationalStressIncident",
                Family: "ops_stress",
                Weight: 14,
                Keywords:
                [
                    "429", "rate limit", "throttling", "throttled", "latency spike",
                    "degraded performance", "inference timeout", "elevated error", "outage",
                    "service disruption", "circuit breaker", "dead letter queue"
                ])
        ],
        CoOccurrenceRules:
        [
            new CoOccurrenceRule(
                Name: "AwsPlusAiAgentPlusPain",
                Bonus: 15,
                RequiredFamilies: ["aws_stack", "ai_agents", "agent_cost"]),
            new CoOccurrenceRule(
                Name: "AgentStackPlusLoopCost",
                Bonus: 12,
                RequiredFamilies: ["ai_agents", "agent_cost"]),
            new CoOccurrenceRule(
                Name: "AwsPlusFinOpsPlusHiring",
                Bonus: 12,
                RequiredFamilies: ["aws_stack", "aws_finops", "hiring_budget"]),
            new CoOccurrenceRule(
                Name: "AwsPlusAiPlusHiring",
                Bonus: 10,
                RequiredFamilies: ["aws_stack", "ai_agents", "hiring_budget"]),
            new CoOccurrenceRule(
                Name: "AiOrAwsPlusOpsStress",
                Bonus: 10,
                RequiredFamilies: ["ai_agents", "ops_stress"]),
            new CoOccurrenceRule(
                Name: "AwsFinOpsPlusOpsStress",
                Bonus: 10,
                RequiredFamilies: ["aws_finops", "ops_stress"])
        ],
        TechTagRules:
        [
            new TechTagRule("AWS", ["aws", "amazon web services", "amazon bedrock", "aws lambda", "dynamodb", "cloudwatch", "nat gateway"]),
            new TechTagRule("Bedrock", ["bedrock", "amazon bedrock"]),
            new TechTagRule("Lambda", ["lambda", "aws lambda"]),
            new TechTagRule("DynamoDB", ["dynamodb"]),
            new TechTagRule("LangGraph", ["langgraph"]),
            new TechTagRule("OpenAI", ["openai", "gpt-4", "gpt-5"]),
            new TechTagRule("Anthropic", ["anthropic", "claude"]),
            new TechTagRule("Terraform", ["terraform", "opentofu"]),
            new TechTagRule("Kubernetes", ["kubernetes", "eks", "k8s"]),
            new TechTagRule("Python", ["python", "fastapi", "pydantic"]),
            new TechTagRule("TypeScript", ["typescript", "node.js", "nodejs", "next.js"]),
            new TechTagRule(".NET", [".net", "c#", "dotnet", "asp.net"]),
            new TechTagRule("Go", ["golang"])
        ],
        ExcludedDomains:
        [
            "google.com", "alphabet.com", "meta.com", "facebook.com", "amazon.com", "microsoft.com",
            "apple.com", "netflix.com", "nvidia.com", "amd.com", "openai.com", "anthropic.com",
            "claude.com", "claude.ai", "databricks.com", "llvm.org", "apache.org", "linuxfoundation.org",
            "snowflake.com", "salesforce.com", "oracle.com", "ibm.com", "cisco.com", "intel.com",
            "uber.com", "airbnb.com", "stripe.com", "cloudflare.com", "datadoghq.com", "palantir.com",
            "accenture.com", "deloitte.com", "mckinsey.com", "bcg.com", "bain.com", "infosys.com",
            "tcs.com", "wipro.com", "cognizant.com", "capgemini.com", "epam.com", "toptal.com",
            "randstad.com", "robertHalf.com", "tekSystems.com", "hays.com", "adecco.com"
        ],
        ExcludedSuffixes:
        [
            ".edu", ".gov", ".mil", ".ac.uk", ".gov.uk", ".edu.au", ".gov.au"
        ],
        AgencyPhraseExclusions:
        [
            "on behalf of our client", "staffing agency", "recruiting firm", "recruitment agency",
            "retained search", "executive search firm", "talent partner for our clients",
            "our client is seeking", "third-party recruiter", "staff augmentation agency"
        ],
        RssWatchlistFeeds: []);
}
