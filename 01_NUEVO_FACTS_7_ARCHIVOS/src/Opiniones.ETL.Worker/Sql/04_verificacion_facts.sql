-- Ejecutar sobre Data/opiniones_warehouse.db tras correr el Worker.
PRAGMA foreign_keys = ON;

-- 1. Conteo de la tabla de hechos.
SELECT COUNT(*) AS TotalOpiniones, SUM(CantidadOpiniones) AS TotalMedida
FROM FactOpinion;

-- 2. Distribucion de opiniones por fuente.
SELECT f.Codigo AS Fuente, COUNT(*) AS Opiniones
FROM FactOpinion h JOIN DimFuente f ON h.FuenteKey=f.FuenteKey
GROUP BY f.Codigo ORDER BY f.Codigo;

-- 3. Satisfaccion por producto: NULL no se cuenta como insatisfecho.
SELECT p.ProductoId, COUNT(*) AS Opiniones,
       ROUND(AVG(h.Calificacion),2) AS CalificacionPromedio,
       ROUND(100.0 * AVG(h.EsSatisfecho),2) AS PorcentajeSatisfechos
FROM FactOpinion h JOIN DimProducto p ON h.ProductoKey=p.ProductoKey
GROUP BY p.ProductoId ORDER BY p.ProductoId;

-- 4. Clasificacion del sentimiento.
SELECT s.Codigo, COUNT(*) AS Cantidad
FROM FactOpinion h JOIN DimSentimiento s ON h.SentimientoKey=s.SentimientoKey
GROUP BY s.Codigo ORDER BY s.Codigo;

-- 5. Tendencia mensual.
SELECT d.Anio, d.Mes, COUNT(*) AS Opiniones,
       ROUND(AVG(h.Calificacion),2) AS CalificacionPromedio
FROM FactOpinion h JOIN DimFecha d ON h.FechaKey=d.FechaKey
GROUP BY d.Anio,d.Mes ORDER BY d.Anio,d.Mes;

-- 6. Auditoria: idealmente 0 filas en ambas consultas.
SELECT FuenteKey,IdOrigen,COUNT(*) AS Repeticiones
FROM FactOpinion GROUP BY FuenteKey,IdOrigen HAVING COUNT(*) > 1;
PRAGMA foreign_key_check;
