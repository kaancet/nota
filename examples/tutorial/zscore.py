import polars as pl


def add_zscore(frame: pl.LazyFrame, *, column: str, name: str = "z") -> pl.LazyFrame:
    """Add a column with the z-score of `column` (distance from the mean, in standard deviations)."""
    c = pl.col(column)
    return frame.with_columns(((c - c.mean()) / c.std()).alias(name))
