using CFactory.Contracts;

namespace CFactory.Dashboard;

public interface IReliabilityMetricsSource
{
    Task<ReliabilityLinkReportDto> GetReliabilityReportAsync(MetricsQuery query, long generation, CancellationToken cancellationToken);
    Task<ReliabilityCasePageDto> GetReliabilityCasesAsync(ReliabilityCaseQuery query, long generation, CancellationToken cancellationToken);
}
