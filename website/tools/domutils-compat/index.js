// domutils 4.1 fixes the security advisories against every older version, but it no longer exports isTag.
// The released cheerio-select and css-select 4 and 5 still call it, so the site's build fails without it.
// Delete this folder, and both domutils lines in ../../package.json, once Docusaurus, its search plugin
// and pretty-error use domutils 4.1 or later themselves.
const isTag = ({ type }) => type === 'tag' || type === 'script' || type === 'style';

module.exports = { ...require('domutils-current'), isTag };
