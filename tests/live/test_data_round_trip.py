"""What data_round_trip.py decides without Dataverse: it must see a difference, and must not invent one."""
from __future__ import annotations

import http.client
import io
import urllib.error
import urllib.request
import zipfile
from decimal import Decimal

import pytest

from live import data_round_trip as trip

KEY = (trip.ROW, trip.row_id(1))


@pytest.mark.parametrize("name, old, new", [
    ("statuscode", trip.APPROVED, 1),
    ("agtrt_pick", None, 100000002),
    ("agtrt_yes", None, True),
    ("agtrt_text", "  spaces  ", "spaces"),
    ("agtrt_dec", Decimal("-12345678.0123456789"), Decimal("-12345678.012345679")),
])
def test_a_changed_value_is_a_difference(name, old, new):
    assert len(trip.compare({KEY: {name: old}}, {KEY: {name: new}})) == 1


def test_a_missing_row_an_extra_row_and_a_turned_link_are_differences():
    assert trip.compare({KEY: {}}, {}) == [(f"row {KEY[1]}", "", "missing")]
    assert trip.compare({}, {KEY: {}}) == [(f"row {KEY[1]}", "", "not there before")]
    one, other = (trip.ROW_SELF, "1 to 2"), (trip.ROW_SELF, "2 to 1")
    assert len(trip.compare({one: {"link": True}}, {other: {"link": True}})) == 2


def test_what_dataverse_sets_itself_and_an_equal_number_are_no_difference():
    old = {"modifiedon": "a", "versionnumber": 1, "agtrt_dec": Decimal("1.50")}
    new = {"modifiedon": "b", "versionnumber": 2, "agtrt_dec": Decimal("1.5")}
    assert trip.compare({KEY: old}, {KEY: new}) == []


def test_a_number_is_sent_with_all_its_digits():
    assert trip.to_json({"a": Decimal("-12345678.0123456789"), "b": Decimal("0.0000000001")}) == (
        '{"a": -12345678.0123456789, "b": 0.0000000001}')


def test_the_moved_package_differs_only_in_its_time_and_date_modes(tmp_path):
    package, earlier = tmp_path / "data.zip", tmp_path / "earlier.zip"
    fields = "".join(f'<field name="{name}" type="datetime" />' for name in ("agtrt_local", trip.MOVES))
    with zipfile.ZipFile(package, "w") as target:
        target.writestr("data_schema.xml", f'<entities><entity name="x"><fields>{fields}</fields></entity></entities>')
        target.writestr("data.xml", '<entities timestamp="2026-03-03T10:00:00.1234567Z"><entity name="x" /></entities>')
        target.writestr("files/x", b"content")
    trip.move_dates(package, earlier, 7)
    with zipfile.ZipFile(earlier) as moved:
        assert moved.read("data.xml") == b'<entities timestamp="2026-02-24T10:00:00.1234567Z"><entity name="x" /></entities>'
        assert moved.read("files/x") == b"content"
        schema = moved.read("data_schema.xml").decode()
    assert '<entities dateMode="relativeDaily">' in schema
    assert '<field name="agtrt_local" type="datetime" dateMode="absolute" />' in schema
    assert f'<field name="{trip.MOVES}" type="datetime" />' in schema


def test_it_refuses_an_environment_that_the_sign_in_is_not_for(monkeypatch, capsys):
    for name in ("PPDS_CLIENT_ID", "PPDS_CLIENT_SECRET", "PPDS_TENANT_ID"):
        monkeypatch.setenv(name, "x")
    monkeypatch.setenv("PPDS_ENVIRONMENT_URL", "https://one.crm.dynamics.com")
    monkeypatch.setattr("sys.argv", ["trip", "--environment", "https://two.crm.dynamics.com"])
    assert trip.main() == 2
    assert "another environment" in capsys.readouterr().err


def http_error(code: int) -> urllib.error.HTTPError:
    return urllib.error.HTTPError("https://one.crm.dynamics.com", code, "x", http.client.HTTPMessage(), io.BytesIO(b"x"))


def signed_in(monkeypatch, *answers) -> tuple[trip.Dataverse, list]:
    """Dataverse that gives these answers, one after another."""
    left = list(answers)

    def answer(request, *_, **__):
        found = left.pop(0)
        if isinstance(found, Exception):
            raise found
        return io.BytesIO(found)

    monkeypatch.setattr(trip, "PAUSE", 0)
    monkeypatch.setattr(urllib.request, "urlopen", answer)
    dv = trip.Dataverse("https://one.crm.dynamics.com")
    dv._token, dv._until = "x", float("inf")
    return dv, left


LOST = [http.client.IncompleteRead(b""), urllib.error.URLError("x"), http_error(503)]


@pytest.mark.parametrize("error", LOST)
@pytest.mark.parametrize("method", ["GET", "DELETE"])
def test_a_read_and_a_delete_are_sent_again(monkeypatch, method, error):
    dv, left = signed_in(monkeypatch, error, b"done")
    assert dv.send(method, "x") == b"done" and not left


@pytest.mark.parametrize("error", LOST)
def test_a_write_that_may_have_run_is_not_sent_again(monkeypatch, error):
    dv, left = signed_in(monkeypatch, error, b"done")
    with pytest.raises(trip.CannotRun):
        dv.send("POST", "x")
    assert left == [b"done"]


@pytest.mark.parametrize("error", LOST)
def test_the_sign_in_is_tried_again_and_a_refusal_is_not(monkeypatch, error):
    for name in ("PPDS_CLIENT_ID", "PPDS_CLIENT_SECRET", "PPDS_TENANT_ID"):
        monkeypatch.setenv(name, "x")
    dv, left = signed_in(monkeypatch, error, b'{"access_token": "new", "expires_in": 3600}', http_error(401), b"unused")
    dv._until = 0
    assert dv.token() == "new"
    dv._until = 0
    with pytest.raises(trip.CannotRun, match="401"):
        dv.token()
    assert left == [b"unused"]


@pytest.mark.parametrize("where", ["claim", "round_trip", "clean_up"])
def test_an_unexpected_error_never_looks_like_changed_data(monkeypatch, where):
    for name in ("PPDS_CLIENT_ID", "PPDS_CLIENT_SECRET", "PPDS_TENANT_ID"):
        monkeypatch.setenv(name, "x")
    monkeypatch.setenv("PPDS_ENVIRONMENT_URL", "https://one.crm.dynamics.com")
    monkeypatch.setattr("sys.argv", ["trip", "--environment", "https://one.crm.dynamics.com"])
    monkeypatch.setattr(trip.signal, "signal", lambda *_: None)
    monkeypatch.setattr(trip.Dataverse, "get", lambda *_, **__: {"Detail": {"OrganizationType": "Developer"}})
    monkeypatch.setattr(trip.Ppds, "version", lambda _: "x")
    cleaned = []
    for name, result in (("claim", None), ("round_trip", False), ("clean_up", None)):
        monkeypatch.setattr(trip, name, lambda *_, name=name, result=result: cleaned.append(name) or (
            {}["unexpected"] if name == where else result))
    assert trip.main() == 2
    assert ("clean_up" in cleaned) == (where != "claim")


def test_clean_up_deletes_only_what_this_test_makes():
    deleted = []

    class Stub:
        def get(self, path, missing_ok=False):
            if path.startswith("EntityDefinitions"):
                return None if path.split("?")[0] in deleted else {"LogicalName": "x"}
            gone = path.split("?")[0] in [gone.split("(")[0] for gone in deleted]
            return {"value": [] if gone else [{"solutionid": "s", "publisherid": "p"}]}

        def send(self, method, path, missing_ok=False):
            deleted.append(path)

    trip.clean_up(Stub())
    assert deleted == [*(f"EntityDefinitions(LogicalName='agtrt_agenttest{name}')" for name in ("row", "tag", "parent")),
                       "solutions(s)", "publishers(p)"]
