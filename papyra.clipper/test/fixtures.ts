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
}
