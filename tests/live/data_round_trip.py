"""Export, import and load against a real Dataverse development environment, and compare every column of every row.

    python tests/live/data_round_trip.py --environment https://<org>.crm.dynamics.com --ppds <path to ppds>

It makes three tables of its own with rows that broke earlier versions, and then runs the given ppds:

  1. data schema and data export
  2. data import where some rows are changed and some are gone, with the package's dates moved by a week
  3. data import into the emptied tables, twice
  4. data load of the same rows, into the emptied tables

What Dataverse holds is written and read directly through its Web API, never through ppds, so a fault in ppds can't hide
itself. After each step every column and link must be as before. Everything it made is deleted at the end, also
after a failure. Exit code: 0 nothing differs, 1 something differs, 2 the test could not run or clean up.

Sign-in: the variables ppds reads itself, PPDS_CLIENT_ID, PPDS_CLIENT_SECRET, PPDS_TENANT_ID and PPDS_ENVIRONMENT_URL.

Not covered: products, quotes, orders, cases and other tables with rules of their own; the contents of file columns, which
these commands leave out (step 1 checks that data schema says so); image columns; record owners; duplicate detection rules;
activity tables; packages from Microsoft's own tool; CSV files with a byte order mark; mapping files, so also names in
another case; data copy.
"""
from __future__ import annotations

import argparse
import csv
import http.client
import json
import os
import re
import signal
import subprocess
import sys
import tempfile
import time
import traceback
import urllib.error
import urllib.parse
import urllib.request
import xml.etree.ElementTree as ET
import zipfile
from concurrent.futures import ThreadPoolExecutor
from datetime import datetime, timedelta
from decimal import Decimal
from pathlib import Path
from typing import NamedTuple

PREFIX = "agtrt"
SOLUTION = PUBLISHER = "agenttestroundtrip"
PARENT, TAG, ROW = (f"{PREFIX}_agenttest{name}" for name in ("parent", "tag", "row"))
TABLES = (ROW, TAG, PARENT)  # in the order in which they can be deleted
ROW_TAG, ROW_SELF = f"{PREFIX}_agenttestrowtag", f"{PREFIX}_agenttestrowself"
ABOVE, UNDER, POLY = f"{PREFIX}_above", f"{PREFIX}_parent", f"{PREFIX}_poly"
FILE = f"{PREFIX}_doc"
MOVES = f"{PREFIX}_moves"  # the one date that moves with the package in step 3
TRIES, PAUSE = 5, 10  # seconds between them
NO_ANSWER = (OSError, http.client.HTTPException)  # HTTP errors are among the first, cut-off answers among the second
DEVELOPMENT_TYPES = {"Developer", "CustomerTest", "CustomerFreeTest", "EmailTrial", "Trial"}
MANY = 5100  # more than one page of 5,000
MOVED_DAYS = 7
APPROVED, ARCHIVED = 100000001, 100000002  # status reasons of our own: one active, one inactive

# Set by Dataverse for each write, so they differ after every import. Everything else is compared.
SET_BY_DATAVERSE = {"createdon", "modifiedon", "versionnumber", "_modifiedonbehalfby_value", "@odata.etag"}
LOOKUP_TABLE = "@Microsoft.Dynamics.CRM.lookuplogicalname"


class CannotRun(Exception):
    """The test itself could not go on. Not a finding about ppds."""


def row_id(number: int) -> str:
    return f"a9e17e57-0000-4000-8000-{number:012d}"


# --- Dataverse, without ppds ------------------------------------------------------------------------------------------

def to_json(value) -> str:
    """JSON in which a Decimal keeps all its digits."""
    text = json.dumps(value, default=lambda number: f"\x00{number:f}\x00")
    return re.sub(r'"\\u0000(.*?)\\u0000"', r"\1", text)


class Dataverse:
    def __init__(self, url: str):
        self.url = url.rstrip("/")
        self.api = self.url + "/api/data/v9.2/"
        self._token, self._until = "", 0.0
        self.sets: dict[str, str] = {}

    def token(self) -> str:
        if time.monotonic() > self._until:
            form = urllib.parse.urlencode({
                "grant_type": "client_credentials", "scope": self.url + "/.default",
                "client_id": os.environ["PPDS_CLIENT_ID"], "client_secret": os.environ["PPDS_CLIENT_SECRET"]})
            tenant = urllib.parse.quote(os.environ["PPDS_TENANT_ID"], safe="")
            request = urllib.request.Request(f"https://login.microsoftonline.com/{tenant}/oauth2/v2.0/token", form.encode())
            for attempt in range(TRIES):
                try:
                    with urllib.request.urlopen(request, timeout=60) as answer:
                        signed_in = json.load(answer)
                    break
                except NO_ANSWER as error:
                    code = getattr(error, "code", 503)  # an HTTP error has one, a lost connection has none
                    if attempt == TRIES - 1 or (code < 500 and code != 429):
                        raise CannotRun(f"sign-in failed: {error}") from None
                    time.sleep(PAUSE)
            self._token, self._until = signed_in["access_token"], time.monotonic() + signed_in["expires_in"] / 2
        return self._token

    def send(self, method: str, path: str, body=None, headers: dict | None = None, missing_ok=False,
             repeatable: bool | None = None) -> bytes | None:
        """Sends one request. Repeats it when Dataverse says that it did not run (throttled or locked).

        After a server error or a lost answer it may have run, so then only a read or a delete is sent again.
        """
        repeatable = method in ("GET", "DELETE") if repeatable is None else repeatable
        address = (path if path.startswith("https://") else self.api + path).replace(" ", "%20")
        if not address.startswith(self.url + "/"):
            raise CannotRun("Dataverse named an address outside the environment")
        data = body if body is None or isinstance(body, bytes) else to_json(body).encode()
        all_headers = {"Accept": "application/json", "OData-Version": "4.0", "OData-MaxVersion": "4.0",
                       "Content-Type": "application/json; charset=utf-8", **(headers or {})}
        for attempt in range(12):
            all_headers["Authorization"] = "Bearer " + self.token()
            try:
                with urllib.request.urlopen(urllib.request.Request(address, data, all_headers, method=method),
                                            timeout=600) as answer:
                    return answer.read()
            except urllib.error.HTTPError as error:
                try:
                    text = error.read().decode(errors="replace")
                except NO_ANSWER:
                    text = "(the answer was cut off)"
                if missing_ok and error.code == 404:
                    return None
                # 0x80071151 and 0x8004f06x: another change of tables or solutions is running.
                if attempt < 11 and (error.code == 429 or re.search(r"0x80071151|0x8004f06\d|0x80090412", text, re.I)):
                    time.sleep(min(int(error.headers.get("Retry-After") or 15), 300))
                    continue
                if not repeatable or error.code < 500 or attempt >= TRIES - 1:
                    raise CannotRun(f"{method} {path[:200]}: HTTP {error.code} {text[:1000]}") from None
                time.sleep(PAUSE)
            except NO_ANSWER as error:
                if not repeatable or attempt >= TRIES - 1:
                    raise CannotRun(f"{method} {path[:200]}: {error!r}") from None
                time.sleep(PAUSE)
        raise AssertionError("unreachable")

    def get(self, path: str, **options):
        answer = self.send("GET", path, **options)
        return None if answer is None else json.loads(answer, parse_float=Decimal)

    def all_rows(self, path: str) -> list[dict]:
        rows: list[dict] = []
        while path:
            page = self.get(path, headers={"Prefer": 'odata.include-annotations="*",odata.maxpagesize=5000'})
            rows += page["value"]
            path = page.get("@odata.nextLink")
        return rows

    def set_of(self, table: str) -> str:
        if table not in self.sets:
            self.sets[table] = self.get(f"EntityDefinitions(LogicalName='{table}')?$select=EntitySetName")["EntitySetName"]
        return self.sets[table]

    def write(self, message: str, table: str, rows: list[dict]) -> None:
        """CreateMultiple or UpdateMultiple."""
        for start in range(0, len(rows), 500):
            targets = [{"@odata.type": f"Microsoft.Dynamics.CRM.{table}", **row} for row in rows[start:start + 500]]
            self.send("POST", f"{self.set_of(table)}/Microsoft.Dynamics.CRM.{message}", {"Targets": targets})

    def delete(self, table: str, ids: list[str]) -> None:
        """Deletes rows of one of our own tables."""
        assert table in TABLES
        entity_set = self.set_of(table)

        def send(some: list[str]) -> None:
            parts = "".join(
                "--part\r\nContent-Type: application/http\r\nContent-Transfer-Encoding: binary\r\n\r\n"
                f"DELETE /api/data/v9.2/{entity_set}({key}) HTTP/1.1\r\n\r\n\r\n" for key in some)
            self.send("POST", "$batch", (parts + "--part--\r\n").encode(),
                      {"Content-Type": 'multipart/mixed; boundary="part"', "Prefer": "odata.continue-on-error"},
                      repeatable=True)

        with ThreadPoolExecutor(4) as pool:
            list(pool.map(send, [ids[i:i + 50] for i in range(0, len(ids), 50)]))

    def empty(self, table: str) -> None:
        for _ in range(4):
            left = [row[f"{table}id"] for row in self.all_rows(f"{self.set_of(table)}?$select={table}id")]
            if not left:
                return
            self.delete(table, left)
        raise CannotRun(f"{table} could not be emptied")


# --- Our own tables ---------------------------------------------------------------------------------------------------

def label(text: str) -> dict:
    return {"@odata.type": "Microsoft.Dynamics.CRM.Label", "LocalizedLabels": [
        {"@odata.type": "Microsoft.Dynamics.CRM.LocalizedLabel", "Label": text, "LanguageCode": 1033}]}


def column(kind: str, name: str, **settings) -> dict:
    return {"@odata.type": f"Microsoft.Dynamics.CRM.{kind}AttributeMetadata", "SchemaName": f"{PREFIX}_{name}",
            "DisplayName": label(f"agenttest-{name}"),
            "RequiredLevel": {"Value": "None", "CanBeChanged": True, "ManagedPropertyLogicalName": "canmodifyrequirementlevelsettings"},
            **settings}


def choices() -> dict:
    return {"@odata.type": "Microsoft.Dynamics.CRM.OptionSetMetadata", "IsGlobal": False, "OptionSetType": "Picklist",
            "Options": [{"Value": 100000000 + n, "Label": label(f"Option {n}")} for n in (1, 2, 3)]}


def date(name: str, behavior: str, form: str = "DateAndTime") -> dict:
    return column("DateTime", name, Format=form, DateTimeBehavior={"Value": behavior})


def row_columns() -> list[dict]:
    return [
        column("String", "Text", MaxLength=400, FormatName={"Value": "Text"}),
        column("Memo", "Memo", MaxLength=4000, Format="TextArea"),
        column("Integer", "Whole", Format="None", MinValue=-2147483648, MaxValue=2147483647),
        column("BigInt", "Big"),
        column("Decimal", "Dec", Precision=10, MinValue=-100000000000, MaxValue=100000000000),
        column("Double", "Float", Precision=5, MinValue=-100000000000, MaxValue=100000000000),
        column("Money", "Cash", Precision=4, PrecisionSource=0, MinValue=-922337203685477, MaxValue=922337203685477),
        column("Boolean", "Yes", DefaultValue=True, OptionSet={
            "@odata.type": "Microsoft.Dynamics.CRM.BooleanOptionSetMetadata", "OptionSetType": "Boolean",
            "TrueOption": {"Value": 1, "Label": label("Yes")}, "FalseOption": {"Value": 0, "Label": label("No")}}),
        date("Day", "DateOnly", "DateOnly"),
        date("Zone", "TimeZoneIndependent"),
        date("Local", "UserLocal"),
        date("Localday", "UserLocal", "DateOnly"),
        date("Moves", "TimeZoneIndependent"),
        column("Picklist", "Pick", OptionSet=choices(), DefaultFormValue=100000002),
        column("MultiSelectPicklist", "Multi", OptionSet=choices()),
        column("File", "Doc", MaxSizeInKB=10240),
    ]


def claim(dv: Dataverse) -> None:
    """Refuses while anything of another run is there. Only one run can make the publisher, because its id is fixed."""
    if left := leftovers(dv):
        raise CannotRun(f"another round trip is running or was interrupted: {', '.join(left)} exists. "
                        "If none is running, delete it with --clean-up.")
    dv.send("POST", "publishers", {"publisherid": row_id(901), "uniquename": PUBLISHER, "friendlyname": PUBLISHER,
                                   "customizationprefix": PREFIX, "customizationoptionvalueprefix": 17431})


def leftovers(dv: Dataverse) -> list[str]:
    found = [table for table in TABLES
             if dv.get(f"EntityDefinitions(LogicalName='{table}')?$select=LogicalName", missing_ok=True)]
    for kind, name in (("solution", SOLUTION), ("publisher", PUBLISHER)):
        if dv.get(f"{kind}s?$select={kind}id&$filter=uniquename eq '{name}'")["value"]:
            found.append(f"{kind} {name}")
    return found


def clean_up(dv: Dataverse) -> None:
    """Deletes the tables, the solution and the publisher with this test's own names, and nothing else."""
    for table in TABLES:
        if dv.get(f"EntityDefinitions(LogicalName='{table}')?$select=LogicalName", missing_ok=True):
            dv.send("DELETE", f"EntityDefinitions(LogicalName='{table}')", missing_ok=True)
    for kind, name in (("solution", SOLUTION), ("publisher", PUBLISHER)):
        for found in dv.get(f"{kind}s?$select={kind}id&$filter=uniquename eq '{name}'")["value"]:
            dv.send("DELETE", f"{kind}s({found[kind + 'id']})", missing_ok=True)
    if left := leftovers(dv):
        raise CannotRun("could not delete " + ", ".join(left))


def make_tables(dv: Dataverse) -> None:
    dv.send("POST", "solutions", {"solutionid": row_id(902), "uniquename": SOLUTION, "friendlyname": SOLUTION,
                                  "version": "1.0.0.0", "publisherid@odata.bind": f"/publishers({row_id(901)})"})
    ours = {"MSCRM.SolutionUniqueName": SOLUTION}
    for table in (PARENT, TAG, ROW):
        short = table.removeprefix(f"{PREFIX}_agenttest")
        dv.send("POST", "EntityDefinitions", {
            "@odata.type": "Microsoft.Dynamics.CRM.EntityMetadata", "SchemaName": table, "OwnershipType": "UserOwned",
            "DisplayName": label(f"agenttest-{short}"), "DisplayCollectionName": label(f"agenttest-{short}s"),
            "HasActivities": False, "HasNotes": False, "Attributes": [column(
                "String", "Name", IsPrimaryName=True, MaxLength=100, FormatName={"Value": "Text"})]}, ours)
    for definition in row_columns():
        dv.send("POST", f"EntityDefinitions(LogicalName='{ROW}')/Attributes", definition, ours)

    for name, target in ((UNDER, PARENT), (ABOVE, ROW)):
        dv.send("POST", "RelationshipDefinitions", {
            "@odata.type": "Microsoft.Dynamics.CRM.OneToManyRelationshipMetadata", "SchemaName": f"{name}_{ROW}",
            "ReferencedEntity": target, "ReferencedAttribute": f"{target}id", "ReferencingEntity": ROW,
            "Lookup": column("Lookup", name.removeprefix(f"{PREFIX}_"))}, ours)
    dv.send("POST", "CreatePolymorphicLookupAttribute", {
        "OneToManyRelationships": [{"SchemaName": f"{POLY}_{target}", "ReferencedEntity": target, "ReferencingEntity": ROW}
                                   for target in (PARENT, TAG)],
        "Lookup": {"@odata.type": "Microsoft.Dynamics.CRM.ComplexLookupAttributeMetadata", "AttributeType": "Lookup",
                   "AttributeTypeName": {"Value": "LookupType"}, "SchemaName": POLY, "DisplayName": label("agenttest-poly")},
        "SolutionUniqueName": SOLUTION})
    for name, other in ((ROW_TAG, TAG), (ROW_SELF, ROW)):
        dv.send("POST", "RelationshipDefinitions", {
            "@odata.type": "Microsoft.Dynamics.CRM.ManyToManyRelationshipMetadata", "SchemaName": name,
            "IntersectEntityName": name, "Entity1LogicalName": ROW, "Entity2LogicalName": other}, ours)
    for value, state, text in ((APPROVED, 0, "agenttest-Approved"), (ARCHIVED, 1, "agenttest-Archived")):
        dv.send("POST", "InsertStatusValue", {"EntityLogicalName": ROW, "AttributeLogicalName": "statuscode", "Value": value,
                                              "StateCode": state, "Label": label(text), "SolutionUniqueName": SOLUTION})
    entities = "".join(f"<entity>{table}</entity>" for table in TABLES)
    dv.send("POST", "PublishXml", {"ParameterXml": f"<importexportxml><entities>{entities}</entities></importexportxml>"})


# --- Rows -------------------------------------------------------------------------------------------------------------

FULL, CUSTOM, INACTIVE, ARCHIVE, EMPTY, BELOW = range(301, 307)


class Bindings:
    """The names under which a lookup is written. Dataverse chooses them, so they are read."""

    def __init__(self, dv: Dataverse):
        self.dv = dv
        found = dv.get(f"EntityDefinitions(LogicalName='{ROW}')/ManyToOneRelationships?$select=ReferencingAttribute,"
                       "ReferencedEntity,ReferencingEntityNavigationPropertyName")["value"]
        self.names = {(r["ReferencingAttribute"], r["ReferencedEntity"]): r["ReferencingEntityNavigationPropertyName"]
                      for r in found}

    def to(self, lookup: str, table: str, number: int) -> dict:
        return {f"{self.names[lookup, table]}@odata.bind": f"/{self.dv.set_of(table)}({row_id(number)})"}


def named(values: dict) -> dict:
    return {f"{PREFIX}_{name}": value for name, value in values.items()}


def make_rows(dv: Dataverse) -> None:
    link = Bindings(dv).to
    for table, numbers in ((PARENT, (201, 202)), (TAG, (211, 212))):
        dv.write("CreateMultiple", table, [
            {f"{table}id": row_id(n), **named({"name": f'agenttest-{n} <&"> \U0001F680'})} for n in numbers])

    special = {
        FULL: named({
            "text": "<&\"> 'q' ; a,b", "memo": "line1\nline2\n\tline3 \U0001F680 \u00e9 \u6f22", "whole": 2147483647,
            "big": 9007199254740993, "dec": Decimal("-12345678.0123456789"), "float": Decimal("0.12345"),
            "cash": Decimal("-1234.5678"), "yes": False, "day": "2026-02-28", "zone": "2026-03-28T23:30:00Z",
            "local": "2026-03-28T23:30:00Z", "localday": "2026-03-28", "moves": "2026-03-28T23:30:00Z",
            "pick": 100000003, "multi": "100000001,100000003"}) | link(UNDER, PARENT, 201) | link(POLY, PARENT, 202),
        CUSTOM: named({
            "text": "  spaces  ", "whole": -2147483648, "big": -9007199254740993, "dec": Decimal("0.0000000001"),
            "float": Decimal("-1234567.12345"), "cash": Decimal("0.0001"), "yes": True, "day": "1899-12-31",
            "zone": "2026-12-31T23:59:59Z", "local": "1970-01-01T00:00:00Z", "pick": 100000001, "multi": "100000002"})
            | {"statuscode": APPROVED} | link(POLY, TAG, 211),
        INACTIVE: named({"whole": 0, "yes": False, "pick": 100000002}) | link(UNDER, PARENT, 202),
        ARCHIVE: named({"dec": Decimal(0), "yes": True, "pick": 100000003}),
        # The choice has a default and so has the yes/no column, and both are empty here.
        EMPTY: named({"text": None, "yes": None, "pick": None, "multi": None, "local": None}),
        BELOW: named({"yes": True, "pick": 100000001}),
    }
    dv.write("CreateMultiple", ROW, [
        {f"{ROW}id": row_id(n), **named({"name": f"agenttest-r{n}"}), **values} for n, values in special.items()])
    dv.write("CreateMultiple", ROW, [
        {f"{ROW}id": row_id(1000 + n), "statuscode": APPROVED if n % 3 == 0 else 1,
         **named({"name": f"agenttest-many {n}", "whole": n, "yes": None if n % 7 == 0 else n % 2 == 0,
                  "pick": None if n % 5 == 0 else 100000001 + n % 3}),
         **link(UNDER, PARENT, 201 + n % 2)} for n in range(MANY)])

    # A loop of two rows, a chain through the many rows, and the inactive ones.
    dv.write("UpdateMultiple", ROW, [
        {f"{ROW}id": row_id(FULL), **link(ABOVE, ROW, BELOW)}, {f"{ROW}id": row_id(BELOW), **link(ABOVE, ROW, FULL)},
        {f"{ROW}id": row_id(INACTIVE), "statecode": 1, "statuscode": 2},
        {f"{ROW}id": row_id(ARCHIVE), "statecode": 1, "statuscode": ARCHIVED},
        *({f"{ROW}id": row_id(1000 + n), **link(ABOVE, ROW, 1000 + n - 1),
           **({"statecode": 1, "statuscode": ARCHIVED} if n % 50 == 0 else {})} for n in range(1, MANY))])
    for name, one, other in ((ROW_TAG, FULL, 211), (ROW_TAG, FULL, 212), (ROW_TAG, CUSTOM, 212), (ROW_SELF, FULL, CUSTOM)):
        connect(dv, name, one, other)


def link_path(dv: Dataverse, relationship: str, one: int, other: int) -> tuple[str, str]:
    found = dv.get(f"RelationshipDefinitions(SchemaName='{relationship}')/Microsoft.Dynamics.CRM.ManyToManyRelationshipMetadata"
                   "?$select=Entity1NavigationPropertyName")["Entity1NavigationPropertyName"]
    target = dv.set_of(TAG if relationship == ROW_TAG else ROW)
    return f"{dv.set_of(ROW)}({row_id(one)})/{found}", f"{target}({row_id(other)})"


def connect(dv: Dataverse, relationship: str, one: int, other: int) -> None:
    path, target = link_path(dv, relationship, one, other)
    dv.send("POST", f"{path}/$ref", {"@odata.id": dv.api + target})


def disconnect(dv: Dataverse, relationship: str, one: int, other: int) -> None:
    path, _ = link_path(dv, relationship, one, other)
    dv.send("DELETE", f"{path}({row_id(other)})/$ref", missing_ok=True)


GONE = [row_id(1000 + n) for n in range(2, MANY, 4)]  # rows that the import over changed rows has to create again
ONLY_IN_TARGET = {f"{PREFIX}_text": "only in the target", f"{PREFIX}_pick": 100000001, f"{PREFIX}_yes": False}


def change_rows(dv: Dataverse, before: dict) -> dict:
    """Gives every value that the package holds another one, and deletes some rows. Returns what an import should make of it.

    An import never clears a value of an existing row, so the row that is empty in the package keeps what it gets here.
    """
    link = Bindings(dv).to
    other = named({
        "text": "changed", "memo": "changed", "whole": 7, "big": 7, "dec": Decimal("7.5"), "float": Decimal("7.5"),
        "cash": Decimal("7.5"), "day": "2020-01-01", "zone": "2020-01-01T00:00:00Z", "local": "2020-01-01T00:00:00Z",
        "localday": "2020-01-01", "moves": "2020-01-01T00:00:00Z", "multi": "100000002,100000003"})
    changed = []
    for (table, key), row in before.items():
        if table != ROW:
            continue
        new = {name: value for name, value in other.items() if row.get(name) is not None}
        if row[f"{PREFIX}_yes"] is not None:
            new[f"{PREFIX}_yes"] = not row[f"{PREFIX}_yes"]
        if row[f"{PREFIX}_pick"] is not None:
            new[f"{PREFIX}_pick"] = 100000001 + (row[f"{PREFIX}_pick"] - 100000000) % 3
        if row[f"_{UNDER}_value"]:
            new |= link(UNDER, PARENT, 202 if row[f"_{UNDER}_value"] == row_id(201) else 201)
        if row[f"_{ABOVE}_value"]:
            new |= link(ABOVE, ROW, CUSTOM)
        # Inactive rows become active. An active row stays active, because an import never reactivates one.
        changed.append({f"{ROW}id": key, "statecode": 0, "statuscode": APPROVED if row["statuscode"] == 1 else 1, **new})
    dv.write("UpdateMultiple", ROW, changed)
    dv.write("UpdateMultiple", ROW, [{f"{ROW}id": row_id(FULL), **link(POLY, TAG, 212)},
                                     {f"{ROW}id": row_id(CUSTOM), **link(POLY, PARENT, 201)}])
    disconnect(dv, ROW_TAG, FULL, 211)
    disconnect(dv, ROW_SELF, FULL, CUSTOM)
    dv.write("UpdateMultiple", ROW, [{f"{ROW}id": row_id(EMPTY), **ONLY_IN_TARGET}])
    dv.delete(ROW, GONE)
    return before | {(ROW, row_id(EMPTY)): before[ROW, row_id(EMPTY)] | ONLY_IN_TARGET}


# --- Read and compare -------------------------------------------------------------------------------------------------

def read(dv: Dataverse) -> dict:
    """Every row by (table, id), with every column that Dataverse returns, and every link."""
    rows: dict = {}
    for table in (PARENT, TAG, ROW):
        for row in dv.all_rows(dv.set_of(table)):
            values = {name: value for name, value in row.items() if "@" not in name or name.endswith(LOOKUP_TABLE)}
            rows[table, row[f"{table}id"]] = values
    for name in (ROW_TAG, ROW_SELF):
        for link in dv.all_rows(dv.set_of(name)):
            ends = {key: value for key, value in link.items()
                    if "@" not in key and key not in ("versionnumber", f"{name}id")}
            rows[name, " to ".join(ends[key] for key in sorted(ends))] = {"link": True}
    return rows


class Difference(NamedTuple):
    where: str  # table and id
    column: str
    text: str


def compare(expected: dict, actual: dict, only: set[str] | None = None) -> list[Difference]:
    """`only` limits it to some columns."""
    differences = []
    for key in sorted(expected.keys() | actual.keys()):
        where = f"{key[0].removeprefix(PREFIX + '_agenttest')} {key[1]}"
        if key not in actual:
            differences.append(Difference(where, "", "missing"))
        elif key not in expected:
            differences.append(Difference(where, "", "not there before"))
        else:
            old, new = expected[key], actual[key]
            for name in sorted(old.keys() | new.keys()):
                if name in SET_BY_DATAVERSE or (only is not None and name not in only):
                    continue
                if old.get(name) != new.get(name):
                    differences.append(Difference(where, name, f"was {show(old.get(name))}, is {show(new.get(name))}"))
    return differences


def show(value) -> str:
    text = str(value) if isinstance(value, Decimal) else ascii(value)
    return text if len(text) <= 90 else text[:87] + "..."


def moved(rows: dict, days: int) -> dict:
    """The same rows with the one moving date moved."""
    result = {}
    for key, row in rows.items():
        if row.get(MOVES):
            later = datetime.strptime(row[MOVES], "%Y-%m-%dT%H:%M:%SZ") + timedelta(days=days)
            row = {**row, MOVES: later.strftime("%Y-%m-%dT%H:%M:%SZ")}
        result[key] = row
    return result


# --- ppds -------------------------------------------------------------------------------------------------------------

class Ppds:
    def __init__(self, path: str, environment: str, folder: Path):
        self.path, self.environment = path, environment
        # A folder of its own: no saved profile, environment or setting has a say.
        self.variables = {**os.environ, "PPDS_CONFIG_DIR": str(folder / "config")}
        self.problems: list[str] = []

    def version(self) -> str:
        try:
            return subprocess.run([self.path, "--version"], capture_output=True, text=True, encoding="utf-8", timeout=120,
                                  env=self.variables, check=True).stdout.strip()
        except (OSError, subprocess.SubprocessError) as error:
            raise CannotRun(f"{self.path} does not start: {error}") from None

    def run(self, *arguments: str) -> tuple[bool, str]:
        """Whether it succeeded, and what it said on stderr."""
        done = subprocess.run([self.path, *arguments, "--environment", self.environment], capture_output=True, text=True,
                              encoding="utf-8", errors="replace", stdin=subprocess.DEVNULL, timeout=3600, env=self.variables)
        if done.returncode != 0:
            said = (done.stderr.strip() or done.stdout.strip())[-1500:]
            self.problems.append(f"ppds {' '.join(arguments[:2])} ended with exit code {done.returncode}:\n{said}")
        return done.returncode == 0, done.stderr


def move_dates(package: Path, moved_package: Path, days: int) -> None:
    """The package as if it had been exported some days ago, with a date mode for the whole file, as Microsoft's tool writes it."""
    with zipfile.ZipFile(package) as source, zipfile.ZipFile(moved_package, "w", zipfile.ZIP_DEFLATED) as target:
        for item in source.infolist():
            content = source.read(item)
            if item.filename == "data_schema.xml":
                root = ET.fromstring(content)
                root.set("dateMode", "relativeDaily")
                for field in root.iter("field"):
                    if field.get("type") == "datetime" and field.get("name") != MOVES:
                        field.set("dateMode", "absolute")
                content = ET.tostring(root, encoding="utf-8", xml_declaration=True)
            elif item.filename == "data.xml":
                stamp = re.search(rb'timestamp="(\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d)', content[:2000])
                if not stamp:
                    raise CannotRun("the package has no time of export")
                earlier = datetime.strptime(stamp[1].decode(), "%Y-%m-%dT%H:%M:%S") - timedelta(days=days)
                content = content[:stamp.start(1)] + earlier.strftime("%Y-%m-%dT%H:%M:%S").encode() + content[stamp.end(1):]
            target.writestr(item, content)


# data load can't write these: files, links and choices columns have no form in a CSV file, a mapping names one table for a
# lookup, and a new row is always active.
LOADED = ["name", "text", "memo", "whole", "big", "dec", "float", "cash", "yes", "day", "zone", "local", "localday", "moves", "pick"]


def cell(value) -> str:
    if value is None:
        return ""
    if isinstance(value, bool):
        return "true" if value else "false"
    return f"{value:f}" if isinstance(value, Decimal) else str(value)


def load(ppds: Ppds, before: dict, folder: Path) -> tuple[dict, set[str]]:
    """Loads the rows from CSV files. Returns what should be there now, and the columns that say so."""
    names = [f"{PREFIX}_{name}" for name in LOADED]
    lookups = {UNDER: f"_{UNDER}_value", ABOVE: f"_{ABOVE}_value"}

    def run(table: str, columns: dict[str, str], step: str) -> bool:
        file = folder / f"{step}.csv"
        with file.open("w", encoding="utf-8", newline="") as target:
            writer = csv.writer(target)
            writer.writerow(columns)
            for (owner, _), row in before.items():
                if owner == table:
                    writer.writerow(["" if name == "statuscode" and row["statecode"] else cell(row.get(source))
                                     for name, source in columns.items()])
        return ppds.run("data", "load", "--entity", table, "--file", str(file))[0]

    # A row can't point at one that isn't there yet, so the lookup to the same table follows in a second load, an update.
    first = {name: name for name in (f"{ROW}id", *names, "statuscode")} | {UNDER: lookups[UNDER]}
    (run(PARENT, {name: name for name in (f"{PARENT}id", names[0])}, "parents")
     and run(ROW, first, "rows")
     and run(ROW, {f"{ROW}id": f"{ROW}id", ABOVE: lookups[ABOVE]}, "above"))

    # An empty cell is not sent, so a new row gets the column's default. That is intended (#2649).
    defaults = {f"{PREFIX}_pick": 100000002, f"{PREFIX}_yes": True}
    expected = {key: row for key, row in before.items() if key[0] == PARENT}
    for key, row in before.items():
        if key[0] == ROW:
            filled = {name: value for name, value in defaults.items() if row[name] is None}
            expected[key] = {**row, **filled, "statecode": 0, "statuscode": 1 if row["statecode"] else row["statuscode"]}
    return expected, {*names, "statecode", "statuscode", *lookups.values()}


# --- The test ---------------------------------------------------------------------------------------------------------

def report(step: str, differences: list[Difference], ppds: Ppds) -> bool:
    print(f"{'FAILED' if differences or ppds.problems else 'ok    '}  {step}")
    for problem in ppds.problems:
        print("  " + problem.replace("\n", "\n    "))
    groups: dict = {}
    for one in differences:
        groups.setdefault((one.where.split()[0], one.column or one.text), []).append(one)
    for (table, what), found in groups.items():
        print(f"  {table}: {what}: {len(found):,}" + (" (3 shown)" if len(found) > 3 else ""))
        for one in found[:3]:
            print(f"    {one.where.split(maxsplit=1)[1]}: {one.text}")
    good = not differences and not ppds.problems
    ppds.problems.clear()
    return good


def note(text: str) -> None:
    print(text, file=sys.stderr, flush=True)


def explain(what: str, error: Exception) -> None:
    note(f"{what}: {error}" if isinstance(error, CannotRun) else f"{what}:\n{''.join(traceback.format_exception(error))}")


def round_trip(dv: Dataverse, ppds: Ppds, folder: Path) -> bool:
    note("Making tables")
    make_tables(dv)
    note("Making rows")
    make_rows(dv)
    before = read(dv)
    made = 2 + 2 + 6 + MANY + 4
    if len(before) != made or compare(before, read(dv)):
        raise CannotRun(f"the rows can't be read reliably: {len(before):,} of {made:,}")

    note("Exporting")
    schema, package, earlier = folder / "schema.xml", folder / "data.zip", folder / "earlier.zip"
    exported, said = ppds.run("data", "schema", "--entities", ",".join((PARENT, TAG, ROW)), "--output", str(schema))
    if exported and FILE not in said:
        ppds.problems.append(f"ppds data schema left the file column {FILE} out and did not say so")
    if exported:
        exported, _ = ppds.run("data", "export", "--schema", str(schema), "--output", str(package))
    results = [report("export", [], ppds)]
    if exported:
        note("Importing over changed rows")
        move_dates(package, earlier, MOVED_DAYS)
        expected = change_rows(dv, before)
        unchanged = len(before) - len({one.where for one in compare(before, read(dv))})
        if unchanged != 2 + 2 + 2:  # the parents, the tags and two of the links
            raise CannotRun(f"{unchanged} rows and links stayed as they were before the import, not 6")
        ppds.run("data", "import", "--data", str(earlier))
        results.append(report("import over changed rows and gone ones", compare(moved(expected, MOVED_DAYS), read(dv)), ppds))

        note("Importing into empty tables")
        for table in TABLES:
            dv.empty(table)
        ppds.run("data", "import", "--data", str(package))
        results.append(report("import into empty tables", compare(before, read(dv)), ppds))
        ppds.run("data", "import", "--data", str(package))
        results.append(report("the same import again", compare(before, read(dv)), ppds))
    else:
        print("not run: the imports, because there is no package")

    note("Loading CSV files")
    for table in TABLES:
        dv.empty(table)
    expected, columns = load(ppds, before, folder)
    results.append(report("load into empty tables", compare(expected, read(dv), columns), ppds))
    return all(results)


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--environment", required=True, help="full URL of the development environment to test in")
    parser.add_argument("--ppds", default="ppds", help="the ppds to test (default: the one on your PATH)")
    parser.add_argument("--clean-up", action="store_true", help="only delete what an interrupted run left behind")
    options = parser.parse_args()
    sys.stdout.reconfigure(encoding="utf-8")
    try:
        if not re.fullmatch(r"https://[a-z0-9-]+\.crm\d*\.dynamics\.com/?", options.environment, re.I):
            raise CannotRun("--environment takes the full URL of a Dataverse environment")
        missing = [name for name in ("PPDS_CLIENT_ID", "PPDS_CLIENT_SECRET", "PPDS_TENANT_ID", "PPDS_ENVIRONMENT_URL")
                   if not os.environ.get(name)]
        if missing:
            raise CannotRun("not set: " + ", ".join(missing))
        if os.environ["PPDS_ENVIRONMENT_URL"].rstrip("/").lower() != options.environment.rstrip("/").lower():
            raise CannotRun("PPDS_ENVIRONMENT_URL is another environment than --environment")

        dv = Dataverse(options.environment)
        kind = dv.get("RetrieveCurrentOrganization(AccessType=Microsoft.Dynamics.CRM.EndpointAccessType'Default')"
                      )["Detail"]["OrganizationType"]
        if kind not in DEVELOPMENT_TYPES:
            raise CannotRun(f"the environment is of type {kind}, not a development, sandbox or trial environment")
        if options.clean_up:
            clean_up(dv)
            return 0

        with tempfile.TemporaryDirectory(prefix="ppds-round-trip-") as name:
            ppds = Ppds(options.ppds, dv.url, Path(name))
            print(f"ppds {ppds.version()}", flush=True)
            signal.signal(signal.SIGTERM, lambda *_: sys.exit(2))  # so that the tables are deleted then too
            claim(dv)
            try:
                same = round_trip(dv, ppds, Path(name))
            except Exception as error:  # said now, because the clean-up can fail too
                explain("Could not go on", error)
                return 2
            finally:
                note("Deleting the tables")
                clean_up(dv)
        return 0 if same else 1
    except Exception as error:  # never exit code 1, which says that ppds changed data
        explain("Could not run", error)
        return 2


if __name__ == "__main__":
    sys.exit(main())
