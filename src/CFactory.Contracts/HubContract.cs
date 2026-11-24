namespace CFactory.Contracts;

/// <summary>Names shared by the factory's SignalR client and the dashboard's hub.</summary>
public static class HubContract
{
    public const string Path = "/factoryhub";

    // factory -> dashboard (hub methods)
    public const string FactoryState = "FactoryState";
    public const string RunChanged = "RunChanged";
    public const string OutputAppended = "OutputAppended";

    // dashboard -> factory (client result invocation)
    public const string GetRunDetail = "GetRunDetail";
}
