const para = 'Gardens reward patience: the soil, the weather and the long work of small daily attention all show up months later. '
const paragraphs = (n: number) => Array.from({ length: n }, (_, i) => `<p>Part ${i + 1}. ${para}${para}</p>`).join('')

export const FIXTURES = {
  news: `<html><head><title>Rain expected | The Daily</title></head><body>
    <nav><a href="/">Home</a> <a href="/world">World</a> <a href="/search">Site search</a></nav>
    <article><h1>Rain expected</h1><p>By A. Writer</p>${paragraphs(5)}
    <figure><img src="/img/cloud.jpg" alt="A cloud"><figcaption>A cloud.</figcaption></figure>
    <p>Read <a href="../forecast">the forecast</a>.</p></article>
    <aside><a href="/a">Related one</a><a href="/b">Related two</a></aside>
    <script>track()</script></body></html>`,
  docs: `<html><head><title>Using fetch - Docs</title></head><body><main><article><h1>Using fetch</h1>${paragraphs(3)}
    <h2>A request</h2><pre><code class="language-js">const res = await fetch('/x')\nif (!res.ok) throw res</code></pre>
    <h2>Raw output</h2><pre class="lang-text">line one\n  [[ -f x ]]</pre>
    <table><thead><tr><th>Option</th><th>Meaning</th></tr></thead><tbody><tr><td><code>a|b</code></td><td>Either</td></tr></tbody></table>
    </article></main></body></html>`,
  wiki: `<html><head><title>Markdown</title></head><body><div id="content"><h1>Markdown</h1>${paragraphs(4)}
    <pre># Heading\n*emphasis*</pre>
    <table class="wikitable"><caption>Dialects</caption><tbody><tr><td>Name</td><td>Year</td></tr><tr><td>GFM</td><td>2017</td></tr><tr><td>CommonMark</td></tr></tbody></table>
    </div></body></html>`,
  forum: `<html><head><title>My app | Forum</title></head><body><center><table><tbody>
    <tr><td><a href="/">Forum</a> | <a href="/new">new</a></td></tr>
    <tr><td><table><tbody>${Array.from({ length: 12 }, (_, i) => `<tr><td><table><tbody><tr><td><a href="/user?${i}">user${i}</a></td></tr><tr><td><p>Comment ${i}: ${para}</p></td></tr></tbody></table></td></tr>`).join('')}</tbody></table></td></tr>
    </tbody></table></center></body></html>`,
  essay: `<html><head><title>How to work</title></head><body><table><tbody><tr><td><img src="/nav.gif" alt=""></td><td>
    <font face="verdana">${Array.from({ length: 8 }, (_, i) => `Thought ${i + 1}. ${para}${para}<br><br>`).join('')}</font></td></tr></tbody></table></body></html>`,
  links: `<html><head><title>Front page</title></head><body><div id="main">${Array.from({ length: 30 }, (_, i) => `<p><a href="/story/${i}">Headline number ${i} about something that happened today</a></p>`).join('')}</div></body></html>`,
  gemini: `<html><head><title>Google Gemini</title></head><body><nav>New chat Recent Settings</nav><main><infinite-scroller>
    <div class="conversation-container"><user-query><div class="query-text"><span class="cdk-visually-hidden">You said</span><p class="query-text-line">How do I prune roses?</p></div></user-query>
    <model-response><message-content><div class="markdown"><p>Answer one.</p></div></message-content><div class="response-actions"><button>Good response</button></div></model-response></div>
    <div class="conversation-container"><user-query><div class="query-text"><p>Show me code</p></div></user-query>
    <model-response><message-content><div class="markdown"><p>Answer two, much longer. ${para}${para}${para}</p>
    <code-block><div class="code-block-decoration"><span>Python</span><button>Copy code</button></div><pre><code>print("prune")</code></pre></code-block></div></message-content></model-response></div>
    </infinite-scroller></main></body></html>`,
  chatgpt: `<html><head><title>Sorting a list</title></head><body><main>
    <div data-message-author-role="user"><div class="whitespace-pre-wrap">How do I sort?</div></div>
    <div data-message-author-role="assistant"><div class="markdown"><p>Like this:</p><pre><div><div>js</div><button>Copy code</button><div><code class="language-js">list.sort()</code></div></div></pre></div></div>
    </main></body></html>`,
  reddit: `<html><head><title>How do you commute? : r/bangalore</title></head><body>
    <shreddit-post post-title="How do you commute?" author="asker" subreddit-prefixed-name="r/bangalore" created-timestamp="2026-12-02T10:00:00Z" score="120" comment-count="40" post-type="text">
      <shreddit-post-text-body slot="text-body"><div property="schema:articleBody"><p>I moved last week.</p></div></shreddit-post-text-body></shreddit-post>
    <shreddit-comment author="AutoModerator" depth="0" score="1"><div slot="comment"><p>I am a bot</p></div></shreddit-comment>
    <shreddit-comment author="rider" depth="0" score="7"><div slot="commentAvatar"><img src="https://styles.redditmedia.com/snoovatar.png" alt="u/rider avatar"></div><div slot="comment"><p>Take the metro.</p></div>
      <shreddit-comment author="other" depth="1" score="1"><div slot="comment"><p>Agreed.</p></div></shreddit-comment></shreddit-comment>
    </body></html>`,
  fragment: `<html><head><title>Thread</title></head><body><header><a href="/settings">Settings</a></header><main>
    <div class="turn"><section class="post-content"><p>Entry 1. ${para}${para}${para}${para}</p><p>${para}${para}</p></section></div>
    ${Array.from({ length: 8 }, (_, i) => `<div class="turn comment footer-note"><div>Entry ${i + 2}. ${para}${para}</div></div>`).join('')}
    </main></body></html>`,
  avatars: `<html><head><title>Rain</title></head><body><article><h1>Rain</h1>${paragraphs(5)}
    <p><img src="/u/me.jpg" alt="avatar" class="user-avatar"> <img src="/smile.png" width="16" height="16" alt=":)"> <img src="/img/cloud.jpg" alt="A cloud"></p></article></body></html>`,
}
