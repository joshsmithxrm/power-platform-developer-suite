"""The listing identifies the product and links to public docs before installation."""
from tests.extension_listing._helpers import EXT_README, load_package_json


def test_marketplace_intro_names_the_product_and_task():
    intro = EXT_README.read_text(encoding="utf-8").split("## Zero-config install")[0]
    # Ignore the banner: the introduction must also work in plain text.
    prose = " ".join(line for line in intro.splitlines() if not line.startswith(("#", "![")))
    for term in ("Power Platform Developer Suite", "Dataverse", "VS Code", "notebook"):
        assert term in prose


def test_docs_homepage_is_linked_from_the_listing_intro():
    intro = EXT_README.read_text(encoding="utf-8").split("## Zero-config install")[0]
    assert f"]({load_package_json()['homepage']})" in intro
    assert load_package_json()["homepage"] == "https://joshsmithxrm.github.io/power-platform-developer-suite/"
