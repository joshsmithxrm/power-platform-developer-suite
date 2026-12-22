"""The committed PPDS.Plugins key is the one that names the published library (docs/maintainers/RELEASE.md, "Strong-Name Keys")."""
from pathlib import Path
import struct
import subprocess
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[2]
PROJECT = ROOT / "src/PPDS.Plugins"
KEY = PROJECT / "PPDS.Plugins.snk"
PUBLIC_KEY = PROJECT / "PPDS.Plugins.PublicKey"


def number(raw):
    return int.from_bytes(raw, "little")


def test_committed_key_is_the_private_half_of_the_public_key():
    key, public = KEY.read_bytes(), PUBLIC_KEY.read_bytes()
    # Compare without printing either file: a CAPI key blob, and the same public half after a 12-byte header.
    assert len(key) == 596 and key[0] == 0x07 and key[8:12] == b"RSA2"
    assert len(public) == 160 and public[12] == 0x06 and public[20:24] == b"RSA1"
    same_public_half = key[12:148] == public[24:160]
    assert same_public_half, "PPDS.Plugins.snk is not the key that names PPDS.Plugins; never replace it"

    bits, exponent = struct.unpack_from("<II", key, 12)
    assert bits == 1024
    modulus, prime1, prime2 = number(key[20:148]), number(key[148:212]), number(key[212:276])
    private_exponent = number(key[468:596])
    consistent = prime1 * prime2 == modulus and pow(pow(2, exponent, modulus), private_exponent, modulus) == 2
    assert consistent, "PPDS.Plugins.snk does not hold a consistent private key"


def test_every_build_signs_with_the_committed_key():
    project = ET.parse(PROJECT / "PPDS.Plugins.csproj").getroot()
    values = {node.tag: node.text for group in project.iter("PropertyGroup") for node in group}
    assert values["SignAssembly"] == "true"
    assert values["AssemblyOriginatorKeyFile"] == KEY.name
    assert "PublicSign" not in values and "DelaySign" not in values


def test_no_other_strong_name_key_is_tracked():
    tracked = subprocess.run(["git", "ls-files", "*.snk"], cwd=ROOT, capture_output=True, text=True, check=True).stdout
    assert tracked.split() == ["src/PPDS.Plugins/PPDS.Plugins.snk"]
