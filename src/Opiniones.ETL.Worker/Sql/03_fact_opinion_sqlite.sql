-- Modelo estrella: una fila por opinion (FuenteKey, IdOrigen).
-- Compatible con las cinco dimensiones de la practica anterior.
-- La integridad FK se activa desde la conexion C# antes de BEGIN TRANSACTION.
CREATE TABLE IF NOT EXISTS FactOpinion (
    OpinionKey INTEGER PRIMARY KEY AUTOINCREMENT,
    FuenteKey INTEGER NOT NULL,
    IdOrigen TEXT NOT NULL,
    ProductoKey INTEGER NOT NULL,
    ClienteKey INTEGER NOT NULL,
    FechaKey INTEGER NOT NULL,
    SentimientoKey INTEGER NOT NULL,
    Calificacion INTEGER NULL CHECK (Calificacion BETWEEN 1 AND 5),
    EsSatisfecho INTEGER NULL CHECK (EsSatisfecho IN (0,1)),
    CantidadOpiniones INTEGER NOT NULL DEFAULT 1 CHECK (CantidadOpiniones = 1),
    FechaCargaUtc TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ','now')),
    FechaActualizacionUtc TEXT NULL,
    CONSTRAINT UQ_FactOpinion_Origen UNIQUE(FuenteKey, IdOrigen),
    FOREIGN KEY (FuenteKey) REFERENCES DimFuente(FuenteKey),
    FOREIGN KEY (ProductoKey) REFERENCES DimProducto(ProductoKey),
    FOREIGN KEY (ClienteKey) REFERENCES DimCliente(ClienteKey),
    FOREIGN KEY (FechaKey) REFERENCES DimFecha(FechaKey),
    FOREIGN KEY (SentimientoKey) REFERENCES DimSentimiento(SentimientoKey)
);

CREATE INDEX IF NOT EXISTS IX_FactOpinion_FechaProducto
    ON FactOpinion (FechaKey, ProductoKey);
CREATE INDEX IF NOT EXISTS IX_FactOpinion_Sentimiento
    ON FactOpinion (SentimientoKey);
CREATE INDEX IF NOT EXISTS IX_FactOpinion_Cliente
    ON FactOpinion (ClienteKey);
