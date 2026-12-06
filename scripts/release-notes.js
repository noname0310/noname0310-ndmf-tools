// Keep the package changelog complete while publishing only the selected release.
export function extractReleaseNotes(changelog, version) {
  const text = changelog.replace(/\r\n?/g, '\n');
  const headings = [...text.matchAll(/^##[ \t]+([^\n]+)$/gm)];
  const matches = headings.map((heading, index) => ({ heading, index }))
    .filter(({ heading }) => {
      const label = heading[1].trim().split(/\s+/)[0];
      return label === version || label === `[${version}]`;
    });
  if (matches.length !== 1) {
    throw new Error(`Expected exactly one changelog section for ${version}, found ${matches.length}`);
  }
  const { heading, index } = matches[0];
  const end = headings[index + 1]?.index ?? text.length;
  const notes = text.slice(heading.index + heading[0].length, end).trim();
  if (!notes) throw new Error(`Changelog section for ${version} is empty`);
  return `${notes}\n`;
}
