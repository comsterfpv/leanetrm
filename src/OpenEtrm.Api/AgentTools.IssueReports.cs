using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;

namespace OpenEtrm.Api;

sealed record IssueReportArguments(string Kind,string Title,string Body):ToolArguments;

public sealed partial class AgentTools
{
    static readonly JsonSerializerOptions IssueReportJson=new(JsonSerializerDefaults.Web);

    internal GitHubIssues? IssueTracker {get;init;}
    internal AgentWorker? Worker {get;init;}

    // Explicit opt-in tool for automatic assistant bug submission (D568). It exposes no repository or destination
    // parameter: the workspace policy and installation configuration decide where a report goes.
    static AgentTool IssueReportTool=>Tool("submit_issue_report",
        """
        {"type":"object","properties":{"kind":{"type":"string","enum":["bug","request","question"]},
         "title":{"type":"string","minLength":1,"maxLength":120},
         "body":{"type":"string","minLength":1,"maxLength":4000}},
         "required":["kind","title","body"],"additionalProperties":false}
        """,[IssueReports.Submit]);

    static ImmutableArray<ReadAccess> IssueReportAccess(PreviewManifest _)=>[new("issue_report_access",null,IssueReports.Submit)];

    sealed class IssueReportStepHaltedException(string? code):Exception
    {
        public string? Code {get;}=code;
    }

    static ToolCall ParseIssueReport(ToolInput members,JsonElement input)
    {
        // Account for PostgreSQL jsonb::text inserting one space after each ',' and ':' so record_tool_step's
        // 8,192-byte guard cannot fail after request_agent_issue_report commits (matches PreparedCurve).
        var serialized=input.GetRawText();
        if(Encoding.UTF8.GetByteCount(serialized)+serialized.Count(c=>c is ',' or ':')>8192)throw ToolInput.Invalid();
        members.Exactly("kind","title","body");
        var kind=members.Choice("kind","bug","request","question");
        var title=members.Text("title",1,120);
        var body=members.Formula("body");
        if(body.Length>4000||string.IsNullOrWhiteSpace(title)||string.IsNullOrWhiteSpace(body))throw ToolInput.Invalid();
        return new(Operations["issue_reports.submit_v1"],new IssueReportArguments(kind,title,body));
    }

    async Task<ToolStep> RunIssueReport(TurnReads turn,TurnTargets targets,string tool,JsonElement input,ToolCall call,IssueReportArguments arguments,TurnWrites writes,CancellationToken ct)
    {
        var stepNumber=targets.Steps+1;
        var requestId=NameUuid(turn.TurnId,"issue-report:"+stepNumber.ToString(CultureInfo.InvariantCulture));
        var access=IssueReportAccess(database.Manifest);
        DateTimeOffset? boundAt=null;
        ToolStep Step(string? code,string? content,ToolStepEnd end,JsonElement? recorded=null)=>
            new(tool,boundAt is null?null:call.Operation.Id,input,code,boundAt,boundAt is null?[]:access,content,end){Recorded=recorded};
        if(Worker is null)
        {
            logger.LogError("An assistant issue report step failed before admission: missing agent worker.");
            return Step("tool_failed",null,ToolStepEnd.Failure);
        }
        JsonElement retained,recorded;
        try
        {
            // Retain/admit the issue report AND record its tool_steps + tool_read_access (issue_report_access)
            // atomically in one transaction. If the turn is cancelling or publication was refused, throwing rolls
            // back the report row so no orphaned report or unrecorded external dispatch can occur.
            (retained,recorded)=await database.WithAgent(turn.Agent,turn.ReadLimit,[IssueReports.Submit],at=>boundAt=at,
                async (connection,t)=>
                {
                    var result=await writes.RequestIssueReport(connection,stepNumber,requestId,arguments.Kind,arguments.Title,arguments.Body,IssueTracker?.Repository,t);
                    var provisional=new ToolStep(tool,call.Operation.Id,input,null,boundAt,access,null,ToolStepEnd.Result);
                    var stepRecord=await writes.Record(connection,provisional,turn.Pin,t);
                    if(!stepRecord.TryGetProperty("step",out _))
                        throw new IssueReportStepHaltedException(stepRecord.TryGetProperty("refused",out var refused)?refused.GetString():"request_cancelled");
                    return (result,stepRecord);
                },ct);
        }
        catch(IssueReportStepHaltedException halted)
        {
            boundAt=null;
            return halted.Code is null or "request_cancelled"
                ?Step(null,null,ToolStepEnd.Interrupted)
                :Step(halted.Code,null,ToolStepEnd.Failure);
        }
        catch(Exception e)
        {
            var (code,end)=Classify(e);
            if(end==ToolStepEnd.Failure)logger.LogError("An assistant issue report step failed: {ErrorType}",e.GetType().Name);
            return end==ToolStepEnd.Refusal?Step(code,Refusal(code!),end):Step(code,null,end);
        }
        var report=retained.GetProperty("report");
        if(retained.TryGetProperty("claim",out var claimElement)&&claimElement.ValueKind==JsonValueKind.Object)
        {
            var claim=JsonSerializer.Deserialize<IssueReportClaim>(claimElement.GetRawText(),IssueReportJson)!;
            var outcome=IssueTracker is not null?await IssueReports.SendClaim(IssueTracker,claim):IssueReportOutcome.Failed("issue_tracker_unconfigured");
            var completed=false;
            for(var attempt=0;attempt<3&&!completed;attempt++)
            {
                try
                {
                    report=await Worker.Write((connection,t)=>writes.CompleteIssueReport(connection,claim.Id,claim.Attempt,outcome,t));
                    completed=true;
                }
                catch(Exception e) when(AgentWorker.Temporary(e)&&attempt<2)
                {
                    logger.LogWarning("Retrying assistant issue report completion write: {ErrorType}",e.GetType().Name);
                    await Task.Delay(RuntimeSet.WorkerRetry,CancellationToken.None);
                }
                catch(Exception e) when(e is PostgresException or NpgsqlException or OperationCanceledException or InvalidOperationException)
                {
                    logger.LogWarning("Assistant issue report completion could not be recorded: {ErrorType}",e.GetType().Name);
                    break;
                }
            }
            if(!completed)
            {
                // The dispatch was already admitted and may have created a public issue. Return an uncertain result
                // telling the model not to retry; the person or administrator can reconcile it in Issue reports.
                var fallback=new JsonObject
                {
                    ["operation"]=call.Operation.Id,
                    ["report"]=new JsonObject
                    {
                        ["id"]=claim.Id.ToString(),
                        ["kind"]=claim.Kind,
                        ["title"]=claim.Title,
                        ["destination"]="public_repository",
                        ["repository"]=claim.Repository,
                        ["state"]="uncertain",
                        ["attempt"]=claim.Attempt,
                        ["errorCode"]="outcome_unknown"
                    },
                    ["message"]="The tracker outcome could not be confirmed. Do not submit this report again; reconcile it in Issue reports."
                };
                var fallbackContent=Bounded(fallback,1,turn.OutputLimits)
                    ??JsonSerializer.Serialize(new{operation=call.Operation.Id,state="uncertain",message="Outcome unconfirmed; do not resubmit."});
                return Step(null,fallbackContent,ToolStepEnd.Result,recorded);
            }
        }
        var envelope=new JsonObject
        {
            ["operation"]=call.Operation.Id,
            ["report"]=JsonNode.Parse(report.GetRawText())
        };
        var content=Bounded(envelope,1,turn.OutputLimits)
            ??JsonSerializer.Serialize(new{operation=call.Operation.Id,id=report.GetProperty("id").GetString(),state=report.GetProperty("state").GetString()});
        return Step(null,content,ToolStepEnd.Result,recorded);
    }
}
