namespace DangerouslyOffline.Core;

public sealed record DirectorScenario(string Kind,ulong System,string Name,string A,string B,long Start,long End,string Id) : StateRecord;
