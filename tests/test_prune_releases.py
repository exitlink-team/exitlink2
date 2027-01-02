import json
import unittest
from unittest.mock import call, patch

from scripts.prune_releases import prune


@patch('scripts.prune_releases.subprocess')
class ReleaseCleanupTests(unittest.TestCase):
    def test_keeps_newest_prerelease_and_drafts_across_pages(self, gh):
        gh.check_output.return_value = json.dumps([
            [{'id': 4, 'tag_name': 'v3', 'draft': True, 'published_at': None},
             {'id': 3, 'tag_name': 'v1', 'draft': False, 'published_at': '2026-01-02T00:00:00Z'}],
            [{'id': 2, 'tag_name': 'v2-beta', 'draft': False, 'prerelease': True,
              'published_at': '2026-01-03T00:00:00Z'},
             {'id': 1, 'tag_name': 'v1-beta', 'draft': False, 'prerelease': True,
              'published_at': '2026-01-01T00:00:00Z'}],
        ])
        prune('owner/repo', 'v2-beta')
        gh.check_output.assert_called_once_with([
            'gh', 'api', '--paginate', '--slurp', 'repos/owner/repo/releases?per_page=100'
        ])
        self.assertCountEqual(gh.run.call_args_list, [
            call(['gh', 'api', '--method', 'DELETE', f'repos/owner/repo/releases/{i}'], check=True)
            for i in (1, 3)
        ])

    def test_missing_or_outdated_tag_never_deletes_anything(self, gh):
        gh.check_output.return_value = json.dumps([[
            {'id': 1, 'tag_name': 'v1', 'draft': False, 'published_at': '2026-01-01T00:00:00Z'},
            {'id': 2, 'tag_name': 'v2', 'draft': False, 'published_at': '2026-01-02T00:00:00Z'},
        ]])
        for tag in ('v1', 'v3'):
            with self.subTest(tag=tag), self.assertRaises(SystemExit):
                prune('owner/repo', tag)
        gh.run.assert_not_called()
