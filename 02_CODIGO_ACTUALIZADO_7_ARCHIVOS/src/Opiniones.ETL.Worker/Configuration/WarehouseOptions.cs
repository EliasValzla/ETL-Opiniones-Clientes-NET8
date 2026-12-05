namespace Opiniones.ETL.Worker.Configuration;

public sealed class WarehouseOptions
{
    public bool Enabled { get; set; } = true;
    public string FilePath { get; set; } = "Data/opiniones_warehouse.db";
    public bool LoadFacts { get; set; } = true;
    public string FactSchemaPath { get; set; } = "Sql/03_fact_opinion_sqlite.sql";
    public string SchemaPath { get; set; } = "Sql/01_dimensiones_sqlite.sql";
}
