using Microsoft.Diagnostics.Tracing.Etlx;
using Microsoft.Diagnostics.Tracing.Parsers.Clr;

if (args is not [string input, string output])
    throw new ArgumentException("Expected a Mail import .nettrace and a new CSV path.");

var path = TraceLog.CreateFromEventPipeDataFile(input);
using var log = new TraceLog(path);
bool active = false;
int starts = 0, stops = 0;
var counts = new Dictionary<(string Group, string Kind, string Name), (long Ticks, long Weight)>();
string[] routes =
[
    "SaveSummariesAsync", "RecordSerializer.Deserialize", "TableTransaction.GetRecordIds",
    "Table.TryGetColumns", "SqlEngine.ExecuteSelect", "Query.Execute", "TableTransaction.Commit",
    "TransactionJournal.Prepare", "SchemaValidator.ValidateAndClone", "RecordSerializer.Serialize"
];
foreach (var entry in log.Events)
{
    if (entry.ProviderName == "Broiler-PayloadProbe")
    {
        if (entry.ID == (Microsoft.Diagnostics.Tracing.TraceEventID)1) { active = true; starts++; }
        if (entry.ID == (Microsoft.Diagnostics.Tracing.TraceEventID)2) { active = false; stops++; }
        continue;
    }
    if (!active || entry is not GCAllocationTickTraceData tick) continue;

    string kind = tick.AllocationKind.ToString();
    long weight = tick.AllocationAmount64;
    Add("total", kind, "*", weight);
    Add("type", kind, tick.TypeName ?? "<missing>", weight);
    var stack = tick.CallStack();
    if (stack == null) continue;
    Add("stack-present", kind, "*", weight);
    var matched = new bool[routes.Length];
    for (; stack != null; stack = stack.Caller)
    {
        string? frame = stack.CodeAddress.FullMethodName;
        if (frame == null) continue;
        for (int i = 0; i < routes.Length; i++)
            if (!matched[i] && frame.Contains(routes[i], StringComparison.Ordinal))
            {
                Add("inclusive-frame", kind, routes[i], weight);
                matched[i] = true;
            }
    }
}
if (starts != 1 || stops != 1 || !counts.Keys.Any(key => key.Group == "total"))
    throw new InvalidDataException($"Trace did not contain exactly one complete marked import and allocation ticks. Markers={starts}/{stops}.");

using var file = new StreamWriter(new FileStream(output, FileMode.CreateNew, FileAccess.Write));
file.WriteLine("Group,Kind,Name,Ticks,SampledWeightBytes");
foreach (var row in counts.OrderBy(pair => pair.Key.Group, StringComparer.Ordinal).ThenByDescending(pair => pair.Value.Weight))
{
    var (group, kind, name) = row.Key;
    file.WriteLine(FormattableString.Invariant($"{Quote(group)},{Quote(kind)},{Quote(name)},{row.Value.Ticks},{row.Value.Weight}"));
}

void Add(string group, string kind, string name, long weight)
{
    var key = (group, kind, name);
    counts.TryGetValue(key, out var previous);
    counts[key] = (previous.Ticks + 1, previous.Weight + weight);
}

static string Quote(string text) => "\"" + text.Replace("\"", "\"\"") + "\"";
