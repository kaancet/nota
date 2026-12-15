"""nodes/arrays.py: read/write .npy/.npz/netCDF and table <-> array conversions (protocol 1.10)."""

import numpy as np
import polars as pl
import pytest
import xarray as xr
from helpers import _test_array, covers

from nota.nodes.arrays import (filter_array, from_frame, from_list_column, read_netcdf, read_numpy, select,
                               summarize_array, to_frame, write_netcdf, write_numpy)


@covers("source.numpy")
@covers("sink.write_numpy")
def test_npy_and_npz_round_trip(tmp_path):
    da = _test_array()
    p = str(tmp_path / "x.npy")
    assert write_numpy(da, path=p) == p
    back = read_numpy(p, dimensions="trial, neuron, time")
    assert back.dims == ("trial", "neuron", "time") and back.name == "x" and np.array_equal(back.values, da.values)
    z = str(tmp_path / "x.npz")
    write_numpy(da, path=z, key="dff")
    assert read_numpy(z).dims == ("dim_0", "dim_1", "dim_2") and read_numpy(z).name == "dff"


def test_numpy_file_errors(tmp_path):
    z = str(tmp_path / "two.npz")
    np.savez(z, a=np.zeros(2), b=np.ones(2))
    with pytest.raises(ValueError, match=r"holds 2 arrays: name one in key \(a, b\)"):
        read_numpy(z)
    with pytest.raises(ValueError, match="no array 'c'"):
        read_numpy(z, key="c")
    p = str(tmp_path / "m.npy")
    np.save(p, np.zeros((2, 3)))
    with pytest.raises(ValueError, match=r"has 2 axes \(2 × 3\) but 3 names were given"):
        read_numpy(p, dimensions="a, b, c")
    o = str(tmp_path / "o.npy")
    np.save(o, np.array([{"x": 1}], dtype=object))
    with pytest.raises(ValueError, match="Python objects, which nota does not load"):
        read_numpy(o)
    with pytest.raises(ValueError, match="writes .npy or .npz, not .csv"):
        write_numpy(_test_array(), path=str(tmp_path / "x.csv"))


@covers("source.netcdf")
@covers("sink.write_netcdf")
def test_netcdf_keeps_coordinates_and_boolean_labels(tmp_path):
    da = _test_array().assign_coords(phase=("time", ["pre", "pre", "post", "post"]))
    p = str(tmp_path / "x.nc")
    assert write_netcdf(da, path=p) == p
    back = read_netcdf(p)
    xr.testing.assert_identical(back, da)
    assert back.coords["opto"].dtype == bool


@covers("array.from_frame")
@covers("array.to_frame")
def test_table_to_array_and_back():
    t = pl.LazyFrame({"trial": [1, 1, 2, 2], "time": [0.0, 0.1, 0.0, 0.1], "v": [1.0, 2.0, 3.0, 4.0],
                      "opto": [True, True, False, False]})
    da = from_frame(t, dimensions="trial, time", value="v", labels="opto")
    assert da.dims == ("trial", "time") and da.coords["opto"].dims == ("trial",)
    assert da.sel(trial=2, time=0.1).item() == 4.0
    back = to_frame(da).collect().sort("trial", "time")
    assert back.select("trial", "time", "v", "opto").equals(t.collect())


def test_from_frame_errors_and_missing_combinations():
    t = pl.LazyFrame({"a": [1, 1, 2], "b": [0, 1, 0], "v": [1, 2, 3], "w": [5, 6, 7]})
    da = from_frame(t, dimensions="a, b", value="v")
    assert np.isnan(da.sel(a=2, b=1).item()) and da.dtype == np.float64   # a missing combination -> decimals
    with pytest.raises(ValueError, match="each a pair|each a combination|must appear once"):
        from_frame(t, dimensions="a", value="v")
    with pytest.raises(ValueError, match="label column 'w' changes within every a and every b"):
        from_frame(t.with_columns(w=pl.Series([5, 6, 7])), dimensions="a, b", value="v", labels="w")
    with pytest.raises(ValueError, match="no column named 'zz'"):
        from_frame(t, dimensions="a, zz", value="v")


@covers("array.from_list_column")
def test_list_column_pads_and_labels():
    t = pl.LazyFrame({"trial": [7, 8, 9], "opto": [True, False, True], "trace": [[1, 2, 3], [4], None]})
    da = from_list_column(t, column="trace", row_values="trial", labels="opto")
    assert da.dims == ("trial", "time") and da.shape == (3, 3)
    assert da.coords["trial"].values.tolist() == [7, 8, 9] and da.coords["opto"].values.tolist() == [True, False, True]
    assert np.isnan(da.values[1, 1:]).all() and np.isnan(da.values[2]).all() and da.values[0].tolist() == [1, 2, 3]


def test_list_column_cut_and_stop():
    t = pl.LazyFrame({"trace": [[1.0, 2.0, 3.0], [4.0, 5.0]]})
    assert from_list_column(t, column="trace", uneven="cut to the shortest").shape == (2, 2)
    with pytest.raises(ValueError, match=r"different lengths \(2 to 3\)"):
        from_list_column(t, column="trace", uneven="stop with an error")
    with pytest.raises(ValueError, match="not a list column"):
        from_list_column(pl.LazyFrame({"x": [1]}), column="x")


@covers("array.select")
def test_select_by_position_and_value():
    da = _test_array()   # trial 3 x neuron 2 x time 4, time = 0, 0.033, 0.066, 0.1
    assert select(da, dimension="neuron", start="1").dims == ("trial", "time")
    assert select(da, dimension="time", start="1", end="2").sizes["time"] == 2   # end included
    one = select(da, dimension="time", by="value", start="0.066")
    assert "time" not in one.dims and float(one["time"]) == 0.066
    assert select(da, dimension="time", by="value", start="0", end="0.07")["time"].values.tolist() == [0.0, 0.033, 0.066]


def test_select_nearest_and_errors():
    da = _test_array()
    with pytest.raises(ValueError, match="no time = 0.05; nearest is 0.066"):
        select(da, dimension="time", by="value", start="0.05")
    with pytest.warns(UserWarning, match="took the nearest, 0.066"):
        assert float(select(da, dimension="time", by="value", start="0.05", nearest_if_no_match=True)["time"]) == 0.066
    with pytest.raises(ValueError, match=r"time has 4 positions \(0–3\), not 4"):
        select(da, dimension="time", start="4")
    with pytest.raises(ValueError, match="end comes before start"):
        select(da, dimension="time", start="2", end="1")
    with pytest.raises(ValueError, match="no time lies between 0.5 and 0.6"):
        select(da, dimension="time", by="value", start="0.5", end="0.6")
    with pytest.raises(ValueError, match="no dimension named 'x'. Dimensions: trial, neuron, time"):
        select(da, dimension="x", start="0")
    with pytest.raises(ValueError, match="give start"):
        select(da, dimension="time")


@covers("array.filter")
def test_filter_on_a_label():
    da = _test_array().assign_coords(outcome=("trial", ["hit", "miss", "none"]))
    assert filter_array(da, label="opto", value="true")["trial"].size == 2
    assert filter_array(da, label="opto", condition="≠", value="yes")["outcome"].values.tolist() == ["miss"]
    assert filter_array(da, label="outcome", condition="is one of", value="hit, miss")["outcome"].values.tolist() == ["hit", "miss"]
    assert filter_array(da, label="time", condition="≥", value="0.066")["time"].values.tolist() == [0.066, 0.1]
    with pytest.raises(ValueError, match="no label named 'zz'"):
        filter_array(da, label="zz", value="1")
    with pytest.raises(ValueError, match="'maybe' is not a true/false"):
        filter_array(da, label="opto", value="maybe")
    with pytest.raises(ValueError, match="no trial has outcome = draw"):
        filter_array(da, label="outcome", value="draw")


@covers("array.summarize")
def test_summarize_over_dimensions_and_by_label():
    da = _test_array()
    mean = summarize_array(da, dimensions="trial")
    assert mean.dims == ("neuron", "time") and mean.values[0].tolist() == [8.0, 9.0, 10.0, 11.0]
    assert "opto" not in mean.coords and "time" in mean.coords   # collapsed labels go, kept ones stay
    by = summarize_array(da, dimensions="trial", by="opto")
    assert by.dims[0] == "opto" and by.sel(opto=False, neuron=0).values.tolist() == [8.0, 9.0, 10.0, 11.0]
    padded = da.copy(data=da.values.copy())
    padded[0, 0, 0] = np.nan
    assert summarize_array(padded, dimensions="trial", statistic="count").values[0, 0] == 2   # missing skipped
    assert summarize_array(padded, dimensions="trial").values[0, 0] == 12.0
    assert summarize_array(da, dimensions="trial", statistic="std").values[0, 0] == 8.0       # 0, 8, 16 with n - 1 (n would give 6.53)
    assert summarize_array(da, dimensions="trial, neuron, time").ndim == 0


def test_summarize_errors():
    da = _test_array()
    with pytest.raises(ValueError, match="name at least one dimension"):
        summarize_array(da, dimensions="")
    with pytest.raises(ValueError, match="no label named 'zz'. Labels: opto"):
        summarize_array(da, dimensions="trial", by="zz")
    with pytest.raises(ValueError, match="by 'opto' sits on trial, which is not collapsed"):
        summarize_array(da, dimensions="time", by="opto")
