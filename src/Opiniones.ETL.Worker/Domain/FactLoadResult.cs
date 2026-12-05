namespace Opiniones.ETL.Worker.Domain;

public sealed record FactLoadResult(
    int OpinionesLeidas,
    int OpinionesUnicas,
    int Insertadas,
    int Actualizadas,
    int SinCambios,
    int DuplicadasEnLote,
    int TotalHechos,
    string RutaBaseDatos);
