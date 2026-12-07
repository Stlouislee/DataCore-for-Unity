# Regenerates the Parquet fixtures (pyarrow 19): python make_parquet.py
import datetime as dt, decimal, uuid
import pyarrow as pa, pyarrow.parquet as pq

n = 7
t = pa.table({
    "id": pa.array(range(1, n + 1), pa.int32()),
    "big": pa.array([i * 10_000_000_000 for i in range(n)], pa.int64()),
    "f32": pa.array([0.5 * i for i in range(n)], pa.float32()),
    "score": pa.array([None if i % 3 == 0 else i * 1.25 for i in range(n)], pa.float64()),
    "ok": pa.array([i % 2 == 0 for i in range(n)], pa.bool_()),
    "name": pa.array([None if i == 2 else f"name-{i % 3}" for i in range(n)], pa.string()),
    "day": pa.array([dt.date(2024, 1, 1 + i) for i in range(n)], pa.date32()),
    "at_us": pa.array([dt.datetime(2024, 1, 1, 12, 0, i, 123456, tzinfo=dt.timezone.utc) for i in range(n)], pa.timestamp("us", tz="UTC")),
    "at_ms": pa.array([dt.datetime(2024, 1, 1, 12, 0, i, 5000) for i in range(n)], pa.timestamp("ms")),
    "at_ns": pa.array([1_700_000_000_123_456_789 + i for i in range(n)], pa.timestamp("ns", tz="UTC")),
    "price": pa.array([decimal.Decimal(f"{i}.{i}5") if i != 4 else None for i in range(n)], pa.decimal128(10, 2)),
    "neg": pa.array([decimal.Decimal(f"-{i}.5") for i in range(n)], pa.decimal128(20, 1)),
    "blob": pa.array([bytes([i, 255 - i]) for i in range(n)], pa.binary()),
    "uid": pa.array([uuid.UUID(int=i).bytes for i in range(n)], pa.binary(16)),
})
pq.write_table(t, "basic_snappy.parquet", row_group_size=3)                      # dictionary + RLE, snappy, v1 pages
pq.write_table(t, "v2_gzip_plain.parquet", data_page_version="2.0", compression="gzip", use_dictionary=False)
pq.write_table(t.select(["id", "big", "name"]), "delta_uncompressed.parquet", compression="none", use_dictionary=False,
               column_encoding={"id": "DELTA_BINARY_PACKED", "big": "DELTA_BINARY_PACKED"})
pq.write_table(pa.table({"id": pa.array(range(300), pa.int64()), "v": pa.array([i % 5 for i in range(300)], pa.int32())}),
               "many_rows.parquet", data_page_size=256, row_group_size=128)
pq.write_table(pa.table({"tags": pa.array([[1, 2], [3]], pa.list_(pa.int32()))}), "nested.parquet")
