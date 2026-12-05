using Opiniones.ETL.Worker.Domain;

namespace Opiniones.ETL.Worker.Application;

public interface IFactLoader
{
    Task<FactLoadResult> CargarAsync(IReadOnlyCollection<string> rutasStaging,
        CancellationToken cancellationToken);
}
