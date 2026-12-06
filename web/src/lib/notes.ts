import { marked, type Tokens } from 'marked'

const escape = (s: string) => s.replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;')

/**
 * Release notes (Markdown from the changelog, fetched from GitHub) as HTML. They come from the internet, so unlike the
 * built-in help: raw HTML is shown as text, images aren't loaded, and only https links are kept.
 */
export function renderReleaseNotes(markdown: string): string {
  const renderer = new marked.Renderer()
  renderer.html = ({ text }: Tokens.HTML | Tokens.Tag) => escape(text)
  renderer.image = ({ text }: Tokens.Image) => escape(text)
  renderer.heading = function ({ tokens }: Tokens.Heading) {
    return `<h4>${this.parser.parseInline(tokens)}</h4>\n`
  }
  renderer.link = function ({ href, tokens }: Tokens.Link) {
    const text = this.parser.parseInline(tokens)
    return /^https:\/\//i.test(href) ? `<a href="${escape(href)}" target="_blank" rel="noopener noreferrer">${text}</a>` : text
  }
  return marked.parse(markdown, { renderer, async: false, gfm: true })
}
