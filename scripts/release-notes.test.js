import assert from 'node:assert/strict';
import test from 'node:test';
import { extractReleaseNotes } from './release-notes.js';

test('publishes the exact version without unreleased or historical changes', () => {
  const changelog = '# Changelog\n\n## Unreleased\n\n- Future\n\n'
    + '## 0.0.10\n\n### Fixed\n\n- Current\n\n## 0.0.1\n\n- Initial\n';
  assert.equal(extractReleaseNotes(changelog, '0.0.10'), '### Fixed\n\n- Current\n');
  assert.equal(extractReleaseNotes(changelog, '0.0.1'), '- Initial\n');
});

test('accepts dated bracketed headings and Windows line endings', () => {
  assert.equal(extractReleaseNotes('## [0.0.2] - 2026-12-06\r\n\r\n- Fixed\r\n\r\n'
    + '## [0.0.1]\r\n\r\n- Initial\r\n', '0.0.2'), '- Fixed\n');
});

test('fails instead of publishing missing, empty or ambiguous release notes', () => {
  assert.throws(() => extractReleaseNotes('## 0.0.10\n- Other\n', '0.0.1'), /found 0/);
  assert.throws(() => extractReleaseNotes('## 0.0.1\n\n## 0.0.0\n- Initial\n', '0.0.1'), /empty/);
  assert.throws(() => extractReleaseNotes('## 0.0.1\n- One\n## 0.0.1\n- Two\n', '0.0.1'), /found 2/);
});
