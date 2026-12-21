"""Keep the listing scannable. Detailed procedures belong in the docs."""
from tests.extension_listing._helpers import EXT_README, word_count_for_marketplace


def test_readme_fits_listing_budget() -> None:
    assert word_count_for_marketplace(EXT_README) <= 1200
