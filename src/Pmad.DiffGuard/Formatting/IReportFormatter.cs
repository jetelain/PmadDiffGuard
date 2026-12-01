using Pmad.DiffGuard.Execution;

namespace Pmad.DiffGuard.Formatting;

public interface IReportFormatter
{
    Task FormatAsync(DiffGuardReportModel report, TextWriter writer, CancellationToken cancellationToken = default);
}

