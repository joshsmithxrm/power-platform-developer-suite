"""A dependency's build target must never inherit publishing/OIDC authority."""
from pathlib import Path
import re
import yaml

ROOT = Path(__file__).resolve().parents[2]


def artifact_selection(field):
    return f"${{{{ needs.build-package.outputs.{field} }}}}"


def assert_closed_publish_routing(workflow):
    """Every package, Plugins included, comes from this run's one build job."""
    assert set(workflow['jobs']) == {'require-full-verification', 'build-package', 'publish', 'verify-public-artifact'}
    publisher = workflow['jobs']['publish']
    # A plain dependency: a failed or skipped build skips publishing. A status function would override that.
    assert publisher['needs'] == 'build-package'
    assert not re.search(r'\b(always|failure|cancelled|success)\s*\(', publisher['if'], re.I)
    steps = publisher['steps']
    downloads = [s for s in steps if s.get('uses', '').startswith('actions/download-artifact@')]
    assert len(downloads) == 1
    assert downloads[0]['with']['artifact-ids'] == artifact_selection('artifact-id')
    guard = next(s for s in steps if s.get('id') == 'verify-handoff')
    for variable, field in (
        ('HANDOFF_ARTIFACT_ID', 'artifact-id'),
        ('HANDOFF_ARTIFACT_DIGEST', 'artifact-digest'),
        ('HANDOFF_MANIFEST_SHA256', 'manifest-sha256'),
    ):
        assert guard['env'][variable] == artifact_selection(field)


def assert_upload_only(workflow):
    publisher = workflow['jobs']['publish']
    assert publisher['permissions'].get('id-token') == 'write'
    for step in publisher['steps']:
        command = step.get('run', '')
        assert not re.search(r'\bdotnet\s+(restore|build|pack|test|publish|msbuild|tool)\b', command)
        assert not str(step.get('uses', '')).startswith(('./', 'docker://'))
    assert_closed_publish_routing(workflow)
    assert workflow['jobs']['build-package']['permissions'] == {'contents': 'read'}
    assert 'secrets.' not in str(workflow)


def test_oidc_publisher_has_no_build_or_package_execution():
    assert_upload_only(yaml.safe_load((ROOT/'.github/workflows/publish-nuget.yml').read_text(encoding='utf-8')))
