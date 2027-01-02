"""Keep only the most recently published GitHub release, including prereleases."""
import json
import os
import subprocess


def prune(repo, tag):
    endpoint = f'repos/{repo}/releases'
    # Fetch every page before deleting anything: deletions shift page boundaries.
    pages = json.loads(subprocess.check_output([
        'gh', 'api', '--paginate', '--slurp', f'{endpoint}?per_page=100'
    ]))
    published = [r for page in pages for r in page if not r['draft'] and r['published_at']]
    latest = max(published, key=lambda r: (r['published_at'], r['id']), default=None)
    if not latest or latest['tag_name'] != tag:
        raise SystemExit(f'Cannot confirm {tag} is the newest published release; nothing deleted.')

    for release in published:
        if release['id'] == latest['id']:
            continue
        print(f"Deleting release {release['tag_name']} (keeping {tag})", flush=True)
        subprocess.run(['gh', 'api', '--method', 'DELETE', f"{endpoint}/{release['id']}"], check=True)


if __name__ == '__main__':
    prune(os.environ['GITHUB_REPOSITORY'], os.environ['GITHUB_REF_NAME'])
