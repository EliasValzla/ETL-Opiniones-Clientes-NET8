using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using Opiniones.ETL.Worker.Application;
using Opiniones.ETL.Worker.Configuration;
using Opiniones.ETL.Worker.Domain;

namespace Opiniones.ETL.Worker.Infrastructure;

/// <summary>
/// Carga solo la informacion necesaria para analizar las opiniones.
/// Una fila por (FuenteKey, IdOrigen), siempre con referencias dimensionales validas.
/// Repeticiones identicas no producen escrituras; cambios producen UPDATE, no duplicados.
/// </summary>
public sealed class SqliteFactLoader : IFactLoader
{
    private readonly WarehouseOptions _options;
    private readonly IHostEnvironment _host;
    private readonly ILogger<SqliteFactLoader> _logger;

    public SqliteFactLoader(IOptions<WarehouseOptions> options,
        IHostEnvironment host, ILogger<SqliteFactLoader> logger)
    {
        _options = options.Value;
        _host = host;
        _logger = logger;
    }

    // NO almacena el texto libre: para los indicadores de esta practica basta con IDs y medidas.
    private sealed record FactInput(string Fuente, string IdOrigen, string ProductoId,
        string ClienteId, int FechaKey, string Sentimiento, int? Calificacion,
        int? EsSatisfecho);

    private sealed record FactValues(int FuenteKey, int ProductoKey, int ClienteKey,
        int FechaKey, int SentimientoKey, int? Calificacion, int? EsSatisfecho);

    public async Task<FactLoadResult> CargarAsync(IReadOnlyCollection<string> rutasStaging,
        CancellationToken cancellationToken)
    {
        if (rutasStaging.Count == 0)
            throw new InvalidOperationException("No hay staging de la corrida actual para cargar hechos.");

        var destino = Path.GetFullPath(Path.Combine(_host.ContentRootPath, _options.FilePath));
        var esquemaRuta = Path.GetFullPath(Path.Combine(_host.ContentRootPath, _options.FactSchemaPath));
        if (!File.Exists(esquemaRuta))
            throw new FileNotFoundException("Falta el esquema SQL de hechos.", esquemaRuta);
        if (!File.Exists(destino))
            throw new FileNotFoundException("Antes de cargar hechos deben existir las dimensiones.", destino);

        await using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = destino
        }.ToString());
        await db.OpenAsync(cancellationToken);

        // PRAGMA foreign_keys debe ejecutarse ANTES de iniciar la transaccion.
        await using (var pragma = db.CreateCommand())
        {
            pragma.CommandText = "PRAGMA foreign_keys = ON;";
            await pragma.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var tx = (SqliteTransaction)await db.BeginTransactionAsync(cancellationToken);
        try
        {
            await using (var schema = db.CreateCommand())
            {
                schema.Transaction = tx;
                schema.CommandText = await File.ReadAllTextAsync(esquemaRuta, cancellationToken);
                await schema.ExecuteNonQueryAsync(cancellationToken);
            }

            var leidas = 0;
            var insertadas = 0;
            var actualizadas = 0;
            var sinCambios = 0;
            var repetidasLote = 0;
            // Solo se guardan identificadores y medidas para el control de duplicados.
            var vistos = new Dictionary<(string Fuente, string IdOrigen), FactInput>();

            foreach (var ruta in rutasStaging.OrderBy(x => x, StringComparer.Ordinal))
            {
                await using var archivo = new FileStream(ruta, FileMode.Open, FileAccess.Read,
                    FileShare.Read, 65536, useAsync: true);
                using var lector = new StreamReader(archivo);
                string? linea;
                while ((linea = await lector.ReadLineAsync(cancellationToken)) is not null)
                {
                    if (string.IsNullOrWhiteSpace(linea)) continue;
                    leidas++;
                    var opinion = JsonSerializer.Deserialize<OpinionCruda>(linea)
                        ?? throw new InvalidDataException($"JSON de opinion vacio: {ruta}.");
                    var entrada = NormalizarYValidar(opinion);
                    var id = (entrada.Fuente, entrada.IdOrigen);
                    if (vistos.TryGetValue(id, out var previa))
                    {
                        if (previa != entrada)
                            throw new InvalidDataException(
                                $"Hay opiniones diferentes con el mismo ID de origen: {id.Fuente}/{id.IdOrigen}.");
                        repetidasLote++;
                        continue;
                    }
                    vistos[id] = entrada;

                    var valores = await ResolverClaves(db, tx, entrada, cancellationToken);
                    var anterior = await BuscarHecho(db, tx, valores.FuenteKey,
                        entrada.IdOrigen, cancellationToken);
                    if (anterior is null)
                    {
                        await Insertar(db, tx, entrada.IdOrigen, valores, cancellationToken);
                        insertadas++;
                    }
                    else if (anterior == valores)
                    {
                        sinCambios++;
                    }
                    else
                    {
                        await Actualizar(db, tx, entrada.IdOrigen, valores, cancellationToken);
                        actualizadas++;
                    }
                }
            }

            var total = await Contar(db, tx, cancellationToken);
            await tx.CommitAsync(cancellationToken);
            _logger.LogInformation("Carga de hechos confirmada en SQLite: {Ruta}", destino);
            return new FactLoadResult(leidas, vistos.Count, insertadas, actualizadas,
                sinCambios, repetidasLote, total, destino);
        }
        catch
        {
            await tx.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    private static FactInput NormalizarYValidar(OpinionCruda opinion)
    {
        if (string.IsNullOrWhiteSpace(opinion.IdOrigen) ||
            string.IsNullOrWhiteSpace(opinion.Fuente) ||
            string.IsNullOrWhiteSpace(opinion.ProductoId) ||
            string.IsNullOrWhiteSpace(opinion.ClienteId) ||
            string.IsNullOrWhiteSpace(opinion.Comentario))
            throw new InvalidDataException("Opinion incompleta: faltan identificadores o comentario.");
        if (opinion.FechaUtc == default)
            throw new InvalidDataException("Opinion sin fecha valida.");
        if (opinion.Calificacion is < 1 or > 5)
            throw new InvalidDataException("Calificacion fuera de rango 1 a 5.");

        var fecha = opinion.FechaUtc.ToUniversalTime().Date;
        int fechaKey = fecha.Year * 10000 + fecha.Month * 100 + fecha.Day;
        string sentimiento = opinion.Calificacion switch
        {
            >= 4 and <= 5 => "POSITIVO",
            3 => "NEUTRO",
            >= 1 and <= 2 => "NEGATIVO",
            null => "SIN_NOTA",
            _ => throw new InvalidDataException("Calificacion invalida.")
        };
        int? satisfecho = opinion.Calificacion.HasValue
            ? (opinion.Calificacion.Value >= 4 ? 1 : 0) : null;
        return new FactInput(
            opinion.Fuente.Trim().ToLowerInvariant(),
            opinion.IdOrigen.Trim().ToUpperInvariant(),
            opinion.ProductoId.Trim().ToUpperInvariant(),
            opinion.ClienteId.Trim().ToUpperInvariant(),
            fechaKey, sentimiento, opinion.Calificacion, satisfecho);
    }

    private static async Task<FactValues> ResolverClaves(SqliteConnection db, SqliteTransaction tx,
        FactInput input, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT s.FuenteKey, p.ProductoKey, c.ClienteKey, d.FechaKey,
                   t.SentimientoKey
            FROM DimFuente s
            JOIN DimProducto p ON p.ProductoId = $producto
            JOIN DimCliente c ON c.ClienteId = $cliente
            JOIN DimFecha d ON d.FechaKey = $fecha
            JOIN DimSentimiento t ON t.Codigo = $sentimiento
            WHERE s.Codigo = $fuente LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$fuente", input.Fuente);
        cmd.Parameters.AddWithValue("$producto", input.ProductoId);
        cmd.Parameters.AddWithValue("$cliente", input.ClienteId);
        cmd.Parameters.AddWithValue("$fecha", input.FechaKey);
        cmd.Parameters.AddWithValue("$sentimiento", input.Sentimiento);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            throw new InvalidDataException(
                $"No existen todas las claves dimensionales para {input.Fuente}/{input.IdOrigen}. " +
                "Ejecute primero la carga de dimensiones.");
        return new FactValues(reader.GetInt32(0), reader.GetInt32(1),
            reader.GetInt32(2), reader.GetInt32(3), reader.GetInt32(4),
            input.Calificacion, input.EsSatisfecho);
    }

    private static async Task<FactValues?> BuscarHecho(SqliteConnection db, SqliteTransaction tx,
        int fuenteKey, string idOrigen, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT FuenteKey, ProductoKey, ClienteKey, FechaKey, SentimientoKey,
                   Calificacion, EsSatisfecho
            FROM FactOpinion WHERE FuenteKey=$fuente AND IdOrigen=$id LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$fuente", fuenteKey);
        cmd.Parameters.AddWithValue("$id", idOrigen);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return new FactValues(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2),
            reader.GetInt32(3), reader.GetInt32(4),
            reader.IsDBNull(5) ? null : reader.GetInt32(5),
            reader.IsDBNull(6) ? null : reader.GetInt32(6));
    }

    private static async Task Insertar(SqliteConnection db, SqliteTransaction tx,
        string id, FactValues v, CancellationToken ct)
    {
        await using var cmd = CrearEscritura(db, tx, """
            INSERT INTO FactOpinion
             (FuenteKey, IdOrigen, ProductoKey, ClienteKey, FechaKey,
              SentimientoKey, Calificacion, EsSatisfecho, CantidadOpiniones)
            VALUES ($fuente, $id, $producto, $cliente, $fecha, $sentimiento,
                    $nota, $satisfecho, 1);
            """, id, v);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task Actualizar(SqliteConnection db, SqliteTransaction tx,
        string id, FactValues v, CancellationToken ct)
    {
        await using var cmd = CrearEscritura(db, tx, """
            UPDATE FactOpinion
            SET ProductoKey=$producto, ClienteKey=$cliente, FechaKey=$fecha,
                SentimientoKey=$sentimiento, Calificacion=$nota,
                EsSatisfecho=$satisfecho,
                FechaActualizacionUtc=strftime('%Y-%m-%dT%H:%M:%fZ','now')
            WHERE FuenteKey=$fuente AND IdOrigen=$id;
            """, id, v);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static SqliteCommand CrearEscritura(SqliteConnection db, SqliteTransaction tx,
        string sql, string id, FactValues v)
    {
        var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$fuente", v.FuenteKey);
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$producto", v.ProductoKey);
        cmd.Parameters.AddWithValue("$cliente", v.ClienteKey);
        cmd.Parameters.AddWithValue("$fecha", v.FechaKey);
        cmd.Parameters.AddWithValue("$sentimiento", v.SentimientoKey);
        cmd.Parameters.AddWithValue("$nota", (object?)v.Calificacion ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$satisfecho", (object?)v.EsSatisfecho ?? DBNull.Value);
        return cmd;
    }

    private static async Task<int> Contar(SqliteConnection db, SqliteTransaction tx,
        CancellationToken ct)
    {
        await using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT COUNT(*) FROM FactOpinion;";
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }
}
