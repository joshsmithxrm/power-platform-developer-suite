import Link from '@docusaurus/Link';
import useBaseUrl from '@docusaurus/useBaseUrl';
import useDocusaurusContext from '@docusaurus/useDocusaurusContext';
import Layout from '@theme/Layout';
import styles from './index.module.css';

const guides = [
  ['Investigate a plug-in failure', 'Trace a failed operation back to the plug-in that ran.', '/docs/guides/investigate-plugin'],
  ['Work with an AI agent', 'Give your agent PPDS Skills and connect it to Dataverse.', '/docs/getting-started/ai-agent-skills'],
  ['Build a .NET integration', 'Choose a library for your worker, service, or Azure Function.', '/docs/reference/libraries'],
];

const references = [
  ['PPDS CLI', '/docs/reference/cli'],
  ['PPDS for VS Code', '/docs/reference/extension/commands'],
  ['PPDS MCP', '/docs/reference/mcp'],
  ['PPDS Skills', '/docs/getting-started/ai-agent-skills'],
  ['PPDS .NET SDK', '/docs/reference/libraries'],
];

export default function Home(): React.ReactElement {
  const { siteConfig } = useDocusaurusContext();
  const wordmark = useBaseUrl('/img/ppds-wordmark.svg');
  const symbol = useBaseUrl('/img/ppds-logo.svg');
  return (
    <Layout description={siteConfig.tagline}>
      <main>
        <header className={`hero ${styles.hero}`}>
          <div className={styles.inner}>
            <div className={styles.intro}>
              <img src={wordmark} width="229" height="67" alt="PPDS" />
              <h1>{siteConfig.tagline}</h1>
              <p>Query Dataverse, investigate plug-ins, and automate changes from the tools you already use.</p>
              <div className={styles.actions}>
                <Link className={styles.start} to="/docs/getting-started/first-query">Run your first query <span aria-hidden="true">→</span></Link>
                <Link to="/docs/guides/consumption-patterns">How PPDS fits together</Link>
              </div>
            </div>
            <div className={styles.emblem} aria-hidden="true"><img src={symbol} alt="" /></div>
          </div>
        </header>
        <div className={styles.directory}>
          <section>
            <h2>What are you working on?</h2>
            {guides.map(([title, detail, to]) => (
              <Link className={styles.guide} key={to} to={to}>
                <div><strong>{title}</strong><p>{detail}</p></div>
                <span aria-hidden="true">↗</span>
              </Link>
            ))}
          </section>
          <nav aria-label="Tool reference" className={styles.reference}>
            <h2>Tool reference</h2>
            {references.map(([label, to]) => <Link to={to} key={label}>{label}</Link>)}
          </nav>
        </div>
      </main>
    </Layout>
  );
}
