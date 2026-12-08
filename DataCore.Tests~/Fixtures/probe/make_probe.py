# Regenerates the DataFileProbe fixtures (pyarrow 19, openpyxl 3): python make_probe.py
# Every table fixture holds the same three cities: id (int64), name (string), pop (float64), capital (bool).
import json
import pyarrow as pa, pyarrow.parquet as pq, pyarrow.ipc as ipc, pyarrow.feather as feather
import openpyxl

rows = [(1, "Auckland", 1.6, False), (2, "Wellington", 0.2, True), (3, "Christchurch", 0.4, False)]
cols = ["id", "name", "pop", "capital"]


def text(path, s):
    with open(path, "w", encoding="utf-8", newline="") as f:
        f.write(s)


def delimited(d):
    return d.join(cols) + "\n" + "".join(d.join([str(i), n, str(p), str(c).lower()]) + "\n" for i, n, p, c in rows)


text("cities.csv", delimited(","))
text("cities.tsv", delimited("\t"))
text("cities_semicolon.csv", delimited(";"))
text("cities.json", json.dumps([dict(zip(cols, r)) for r in rows], indent=2) + "\n")
text("cities.jsonl", "".join(json.dumps(dict(zip(cols, r))) + "\n" for r in rows))
text("cities.geojson", json.dumps({"type": "FeatureCollection", "features": [
    {"type": "Feature", "id": i, "geometry": {"type": "Point", "coordinates": [174.0 + i, -36.0 - i]},
     "properties": {"name": n, "pop": p, "capital": c}} for i, n, p, c in rows]}, indent=2) + "\n")
text("graph.graphml", """<?xml version="1.0" encoding="UTF-8"?>
<graphml xmlns="http://graphml.graphdrawing.org/xmlns">
  <key id="d0" for="node" attr.name="label" attr.type="string"/>
  <key id="d1" for="edge" attr.name="weight" attr.type="double"/>
  <graph id="G" edgedefault="directed">
    <node id="a"><data key="d0">Auckland</data></node>
    <node id="b"><data key="d0">Wellington</data></node>
    <node id="c"><data key="d0">Christchurch</data></node>
    <edge source="a" target="b"><data key="d1">1.5</data></edge>
    <edge source="b" target="c"><data key="d1">2.5</data></edge>
  </graph>
</graphml>
""")
# Problems: 'pop' holds text in one row, and id 2 repeats.
text("cities_bad.csv", "id,name,pop,capital\n1,Auckland,1.6,false\n2,Wellington,lots,true\n2,Christchurch,0.4,false\n")

wb = openpyxl.Workbook()
ws = wb.active
ws.title = "cities"
ws.append(cols)
for r in rows:
    ws.append(list(r))
wb.save("cities.xlsx")

t = pa.table({"id": pa.array([r[0] for r in rows], pa.int64()), "name": [r[1] for r in rows],
              "pop": pa.array([r[2] for r in rows], pa.float64()), "capital": [r[3] for r in rows]})
pq.write_table(t, "cities.parquet")
feather.write_feather(t, "cities.arrow", compression="uncompressed")   # Arrow IPC file format (Feather v2)
sink = ipc.new_stream("cities.arrows", t.schema)                       # Arrow IPC stream format
sink.write_table(t)
sink.close()
