"""Offline NuGet OIDC publisher boundary checks (release AC-39–42)."""
from __future__ import annotations

from pathlib import Path
import os
import shutil
import subprocess

import pytest
import yaml
from hang_bound import CHILD_PROCESS_HANG_BOUND_SECONDS  # tests/conftest.py puts tests/ on sys.path

ROOT = Path(__file__).resolve().parents[2]
PATH = ROOT / '.github/workflows/publish-nuget.yml'
LOGIN = 'NuGet/login@8d196754b4036150537f80ac539e15c2f1028841'
TEMP_KEY = '${{ steps.nuget-login.outputs.NUGET_API_KEY }}'
USER = 'joshsmithxrm'
TAGS = ['v*', 'Plugins-v*']


@pytest.fixture(scope='module')
def workflow():
    return yaml.safe_load(PATH.read_text(encoding='utf-8'))


def publishing(workflow):
    return workflow['jobs']['publish']


def test_exact_release_tag_entry_points(workflow):
    assert (workflow.get('on') or workflow.get(True)) == {'push': {'tags': TAGS}}
    condition = publishing(workflow)['if']
    assert "github.repository == 'joshsmithxrm/power-platform-developer-suite'" in condition
    assert "github.event_name == 'push'" in condition
    assert "github.ref_type == 'tag'" in condition
    for tag in TAGS:
        assert f"startsWith(github.ref, 'refs/tags/{tag[:-1]}')" in condition


def test_oidc_is_publishing_job_only(workflow):
    assert workflow['permissions'] == {'contents': 'read'}
    assert publishing(workflow)['permissions'] == {'contents': 'read', 'actions': 'read', 'id-token': 'write'}
    for name, job in workflow['jobs'].items():
        if name != 'publish':
            expected = {'contents': 'read', 'actions': 'read'} if name == 'require-full-verification' else {'contents': 'read'}
            assert job.get('permissions', workflow['permissions']) == expected
    assert publishing(workflow)['environment'] == 'release'


def test_pinned_login_uses_explicit_creator_configuration(workflow):
    steps = publishing(workflow)['steps']
    login = next(s for s in steps if s.get('id') == 'nuget-login')
    assert login['uses'] == LOGIN
    assert login['with'] == {'user': USER}
    assert not login.get('continue-on-error', False)
    guard = next(s for s in steps if s.get('name') == 'Validate trusted publishing identity')
    assert guard['env'] == {'NUGET_PUBLISH_USER': USER}
    assert 'secrets.' not in str(login) + str(guard)


def test_login_follows_all_preflight_and_immediately_precedes_upload(workflow):
    steps = publishing(workflow)['steps']
    login = next(i for i,s in enumerate(steps) if s.get('id') == 'nuget-login')
    guard = next(i for i,s in enumerate(steps) if s.get('name') == 'Validate trusted publishing identity')
    release = next(i for i,s in enumerate(steps) if s.get('id') == 'verify-handoff')
    build_steps = workflow['jobs']['build-package']['steps']
    build_release = next(i for i,s in enumerate(build_steps) if 'pack_release.sh' in s.get('run', ''))
    pushes = [i for i,s in enumerate(steps) if 'dotnet nuget push' in s.get('run', '')]
    handoff = next(i for i,s in enumerate(build_steps) if s.get('id') == 'handoff')
    assert build_release < handoff
    script = (ROOT / 'scripts/ci/pack_release.sh').read_text(encoding='utf-8')
    order = [script.index(command) for command in
             ('set -euo pipefail', 'dotnet restore', 'dotnet build', 'dotnet pack', 'verify_release_inputs.py nuget')]
    assert order == sorted(order) and 'nuget push' not in script
    assert publishing(workflow)['needs'] == 'build-package'
    assert release < guard < login
    # The full release-input check covers every package, Plugins included.
    assert 'if' not in build_steps[build_release] and 'if' not in build_steps[handoff]
    assert len(pushes) == 2 and pushes[0] == login + 1 and pushes[1] > pushes[0]


def test_both_uploads_use_ephemeral_output_without_stored_key(workflow):
    steps = publishing(workflow)['steps']
    pushes = [s for s in steps if 'dotnet nuget push' in s.get('run', '')]
    assert len(pushes) == 2
    for step in pushes:
        assert step['env']['NUGET_API_KEY'] == TEMP_KEY
        assert '--api-key "$NUGET_API_KEY"' in step['run']
        assert '--source https://api.nuget.org/v3/index.json' in step['run']
    assert '--no-symbols' in pushes[0]['run']
    assert '*.snupkg' in pushes[1]['run']
    assert 'secrets.NUGET_API_KEY' not in PATH.read_text(encoding='utf-8')


def upload(workflow, tmp_path, fail_at=None, already_public=()):
    """Run the real upload step with a shell function in place of dotnet, so nothing can leave this computer."""
    step = next(s for s in publishing(workflow)['steps'] if s.get('name') == 'Push packages to NuGet')
    bash = shutil.which('bash')
    assert bash, 'Git Bash is required to execute the checked-in upload step offline'
    stand_in = """
dotnet() {
  [[ "$1 $2" == "nuget push" ]] || exit 90
  name=$(basename "$3")
  if [[ " $ALREADY_PUBLIC " == *" $name "* ]]; then
    [[ " $* " == *" --skip-duplicate "* ]] || { echo "conflict $name"; return 1; }
    echo "skipped $name"
  elif [[ "$name" == "$FAIL_AT" ]]; then
    echo "failed $name"; return 1
  else
    echo "uploaded $name"
  fi
}
"""
    env = {**os.environ, 'NUGET_API_KEY': 'stand-in', 'RUNNER_TEMP': tmp_path.as_posix(), 'VERSION': '2.0.0',
           'PACKAGES': 'PPDS.Dataverse PPDS.Migration PPDS.Cli PPDS.Mcp',
           'FAIL_AT': fail_at or '', 'ALREADY_PUBLIC': ' '.join(already_public)}
    # GitHub starts `shell: bash` with these options.
    result = subprocess.run([bash, '--noprofile', '--norc', '-eo', 'pipefail', '-s'], input=stand_in + step['run'],
                            text=True, capture_output=True, env=env, timeout=CHILD_PROCESS_HANG_BOUND_SECONDS)
    lines = [line for line in result.stdout.splitlines() if not line.startswith('Pushing ')]
    return result.returncode, lines


def test_a_release_that_stopped_halfway_is_completed_by_a_rerun(workflow, tmp_path):
    names = [f'{name}.2.0.0.nupkg' for name in ('PPDS.Dataverse', 'PPDS.Migration', 'PPDS.Cli', 'PPDS.Mcp')]
    assert upload(workflow, tmp_path) == (0, [f'uploaded {name}' for name in names])
    code, lines = upload(workflow, tmp_path, fail_at=names[3])
    assert code != 0 and lines == [*(f'uploaded {name}' for name in names[:3]), f'failed {names[3]}']
    code, lines = upload(workflow, tmp_path, already_public=names[:3])
    assert code == 0 and lines == [*(f'skipped {name}' for name in names[:3]), f'uploaded {names[3]}']


def test_the_first_failed_upload_stops_the_rest(workflow, tmp_path):
    code, lines = upload(workflow, tmp_path, fail_at='PPDS.Dataverse.2.0.0.nupkg')
    assert code != 0 and lines == ['failed PPDS.Dataverse.2.0.0.nupkg']


def test_a_rerun_can_use_the_packages_of_the_first_attempt(workflow):
    build, publish = workflow['jobs']['build-package'], publishing(workflow)
    saved = next(s for s in build['steps'] if s.get('id') == 'package-artifact')
    assert saved['with']['retention-days'] == 30
    guard = next(s for s in publish['steps'] if s.get('id') == 'verify-handoff')
    assert guard['env']['BUILD_ATTEMPT'] == '${{ needs.build-package.outputs.attempt }}'
    assert '--attempt "$BUILD_ATTEMPT" --current-attempt "$GITHUB_RUN_ATTEMPT"' in guard['run']


@pytest.mark.parametrize(('value', 'exit_code'), [
    ('', 1), ('two users', 1), ('user;echo invalid', 1), ('user\nother', 1),
    ('joshsmithxrm', 0), ('individual_creator-1', 0),
])
def test_identity_guard_executes_without_login(workflow, value, exit_code):
    step = next(s for s in publishing(workflow)['steps'] if s.get('name') == 'Validate trusted publishing identity')
    bash = shutil.which('bash')
    assert bash, 'Git Bash is required to execute the checked-in publisher guard offline'
    env = os.environ.copy()
    env['NUGET_PUBLISH_USER'] = value
    result = subprocess.run([bash, '--noprofile', '--norc', '-e', '-s'], input=step['run'],
                            text=True, capture_output=True, env=env, timeout=CHILD_PROCESS_HANG_BOUND_SECONDS)
    assert result.returncode == exit_code
    assert value == '' or value not in result.stdout + result.stderr


def test_publishing_uses_no_stored_secret_and_public_verification_is_retained(workflow):
    assert 'secrets.' not in PATH.read_text(encoding='utf-8')
    build = str(workflow['jobs']['build-package'])
    assert 'PublicSign' not in build and 'DelaySign' not in build
    verification = workflow['jobs']['verify-public-artifact']
    assert verification['needs'] == 'publish'
    assert any('verify_public_release.py' in s.get('run', '') for s in verification['steps'])


def test_runbook_explains_identity_and_activation_boundary():
    text = ' '.join((ROOT / 'docs/maintainers/RELEASE.md').read_text(encoding='utf-8').split())
    for phrase in ('NUGET_PUBLISH_USER', 'individual policy creator', 'joshsmithxrm',
                   'covers only the packages its owner owns', 'token exchange', 'final publication approval'):
        assert phrase in text
