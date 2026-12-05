"""Validación independiente SQL/SQLite de la tabla FactOpinion.

No ejecuta el Worker C#. Reutiliza el DDL real de los archivos Sql y el
mismo pequeño dataset sintético de CSV, reseñas SQL y API local.
"""
import csv, sqlite3, tempfile, re
from pathlib import Path

ROOT=Path(__file__).resolve().parents[1]
WORKER=ROOT/'src/Opiniones.ETL.Worker'
DIM_SQL=(WORKER/'Sql/01_dimensiones_sqlite.sql').read_text(encoding='utf8')
FACT_SQL=(WORKER/'Sql/03_fact_opinion_sqlite.sql').read_text(encoding='utf8')


def datos_demo():
    filas=[]
    with (WORKER/'Data/encuestas.csv').open(encoding='utf8',newline='') as f:
        for r in csv.DictReader(f):
            filas.append(dict(fuente='csv',id=r['IdEncuesta'],producto=r['ProductoId'],
                cliente=r['ClienteId'],fecha=r['Fecha'],calif=int(r['Calificacion']),
                texto=r['Comentario']))

    # Se extraen las filas semilla de DatabaseDemoInitializer.cs para no
    # mantener una segunda lista inventada y desconectada del codigo C#.
    content=(WORKER/'Infrastructure/DatabaseDemoInitializer.cs').read_text(encoding='utf8')
    chunk=content.split('INSERT OR IGNORE INTO Resenas VALUES',1)[1].split('"""',1)[0]
    for id,producto,cliente,texto,nota,fecha in re.findall(
            r"\('([^']+)','([^']+)','([^']+)','([^']+)',(\d+),'([^']+)'\)",chunk):
        filas.append(dict(fuente='base_datos',id=id,producto=producto,
            cliente=cliente,fecha=fecha[:10],calif=int(nota),texto=texto))

    # Contrato de demostración en el código de la API (ver Program.cs).
    api_source=(ROOT/'src/Opiniones.DemoApi/Program.cs').read_text(encoding='utf8')
    pattern=r'new Comentario\("([^\"]+)", "([^\"]+)", "([^\"]+)", "([^\"]+)", (\d+),\s*new DateTime\((\d+), (\d+), (\d+),'
    for id,p,c,t,nota,y,m,d in re.findall(pattern,api_source):
        filas.append(dict(fuente='api_rest',id=id,producto=p,cliente=c,
            fecha=f'{int(y):04d}-{int(m):02d}-{int(d):02d}',calif=int(nota),texto=t))
    return filas


def categoria(n):
    return 'SIN_NOTA' if n is None else ('POSITIVO' if n>=4 else ('NEUTRO' if n==3 else 'NEGATIVO'))


def preparar_dimensiones(db,datos):
    for o in datos:
        k=int(o['fecha'].replace('-',''))
        y,m,d=map(int,o['fecha'].split('-'))
        db.execute('INSERT OR IGNORE INTO DimProducto(ProductoId) VALUES (?)',(o['producto'],))
        db.execute('INSERT OR IGNORE INTO DimCliente(ClienteId) VALUES (?)',(o['cliente'],))
        db.execute('INSERT OR IGNORE INTO DimFecha(FechaKey,Fecha,Anio,Trimestre,Mes,Dia) VALUES (?,?,?,?,?,?)',
                  (k,o['fecha'],y,(m-1)//3+1,m,d))
        db.execute('INSERT OR IGNORE INTO DimFuente(Codigo,Descripcion) VALUES (?,?)',(o['fuente'],o['fuente']))
        db.execute('INSERT OR IGNORE INTO DimSentimiento(Codigo,Descripcion) VALUES (?,?)',
                  (categoria(o['calif']),categoria(o['calif'])))


def resolver(db,o):
    consulta='''SELECT f.FuenteKey,p.ProductoKey,c.ClienteKey,d.FechaKey,s.SentimientoKey
    FROM DimFuente f JOIN DimProducto p ON p.ProductoId=?
      JOIN DimCliente c ON c.ClienteId=? JOIN DimFecha d ON d.FechaKey=?
      JOIN DimSentimiento s ON s.Codigo=? WHERE f.Codigo=?'''
    v=db.execute(consulta,(o['producto'],o['cliente'],int(o['fecha'].replace('-','')),
                         categoria(o['calif']),o['fuente'])).fetchone()
    if v is None: raise ValueError('Referencia dimensional faltante')
    return (*v,o['calif'],int(o['calif']>=4) if o['calif'] is not None else None)


def cargar(db,datos):
    ins=act=sin=0
    for o in datos:
        if not all(o[x] for x in ('fuente','id','producto','cliente','fecha','texto')):
            raise ValueError('Opinion incompleta')
        if o['calif'] is not None and not (1<=o['calif']<=5):
            raise ValueError('Calificacion fuera de rango')
        v=resolver(db,o)
        current=db.execute('''SELECT FuenteKey,ProductoKey,ClienteKey,FechaKey,SentimientoKey,
                  Calificacion,EsSatisfecho FROM FactOpinion WHERE FuenteKey=? AND IdOrigen=?''',
                  (v[0],o['id'])).fetchone()
        if current is None:
            db.execute('''INSERT INTO FactOpinion (FuenteKey,IdOrigen,ProductoKey,ClienteKey,
               FechaKey,SentimientoKey,Calificacion,EsSatisfecho,CantidadOpiniones)
               VALUES (?,?,?,?,?,?,?,?,1)''',(v[0],o['id'],*v[1:]))
            ins+=1
        elif tuple(current)==v:
            sin+=1
        else:
            db.execute('''UPDATE FactOpinion SET ProductoKey=?,ClienteKey=?,FechaKey=?,
               SentimientoKey=?,Calificacion=?,EsSatisfecho=?
               WHERE FuenteKey=? AND IdOrigen=?''',(*v[1:],v[0],o['id']))
            act+=1
    return ins,act,sin


def main():
    datos=datos_demo()
    assert len(datos)==11, f'Dataset inesperado: {len(datos)}'
    assert len({(r['fuente'],r['id']) for r in datos})==11
    with tempfile.TemporaryDirectory() as tmp:
        db=sqlite3.connect(str(Path(tmp)/'opiniones_warehouse.db'))
        db.execute('PRAGMA foreign_keys=ON')
        db.executescript(DIM_SQL)
        db.executescript(FACT_SQL)
        preparar_dimensiones(db,datos)
        db.commit()
        uno=cargar(db,datos);db.commit()
        assert uno==(11,0,0),uno
        assert db.execute('SELECT COUNT(*) FROM FactOpinion').fetchone()[0]==11
        dos=cargar(db,datos);db.commit()
        assert dos==(0,0,11),dos
        modificados=[dict(o) for o in datos]
        modificados[0]['calif']=2
        tres=cargar(db,modificados);db.commit()
        assert tres==(0,1,10),tres
        assert db.execute('SELECT COUNT(*) FROM FactOpinion').fetchone()[0]==11
        fk_rechazada=False
        try:
            db.execute('''INSERT INTO FactOpinion(FuenteKey,IdOrigen,ProductoKey,ClienteKey,
                   FechaKey,SentimientoKey,Calificacion,EsSatisfecho)
                   VALUES (999,'INVAL',1,1,20261001,1,5,1)''')
        except sqlite3.IntegrityError: fk_rechazada=True
        assert fk_rechazada
        db.rollback()
        duplicados=db.execute('''SELECT COUNT(*) FROM
              (SELECT FuenteKey,IdOrigen FROM FactOpinion
               GROUP BY FuenteKey,IdOrigen HAVING COUNT(*)>1)''').fetchone()[0]
        orfanos=db.execute('PRAGMA foreign_key_check').fetchall()
        assert duplicados==0 and orfanos==[],(duplicados,orfanos)
        print('VALIDACION INDEPENDIENTE DE SQLITE - DATOS SINTETICOS DE LA SOLUCION')
        print('Fuentes: CSV=5 / BD=3 / API=3 | Opiniones unicas=11')
        print(f'1ra carga: insertadas={uno[0]}, actualizadas={uno[1]}, sin_cambios={uno[2]}, total=11')
        print(f'2da carga: insertadas={dos[0]}, actualizadas={dos[1]}, sin_cambios={dos[2]}, total=11')
        print(f'Cambio de nota: insertadas={tres[0]}, actualizadas={tres[1]}, sin_cambios={tres[2]}, total=11')
        print(f'Integridad: duplicados={duplicados}, violaciones_FK={len(orfanos)}, FK_invalida_rechazada={fk_rechazada}')
        print('Tablas:')
        for t in ('DimProducto','DimCliente','DimFecha','DimFuente','DimSentimiento','FactOpinion'):
            print(f'  {t}: {db.execute(f"SELECT COUNT(*) FROM {t}").fetchone()[0]}')
        db.close()

if __name__=='__main__':main()
