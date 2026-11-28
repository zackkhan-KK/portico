# Portico marketing site

## Preview locally

From the repository root, run:

```sh
python3 -m http.server 8000 --directory site
```

Then open `http://localhost:8000/` in a browser. The site also works by opening `site/index.html` directly because it has no build step or external requests.

## Verified contrast ratios

Ratios were calculated from the supplied Portico tokens using WCAG relative luminance:

- Navy `#0b1f3a` on white `#ffffff`: 16.52:1
- Navy `#0b1f3a` on base `#f3f5f8`: 15.12:1
- Muted `#475467` on white `#ffffff`: 7.69:1
- Muted `#475467` on base `#f3f5f8`: 7.04:1
- Cobalt `#0047ab` on white `#ffffff`: 8.44:1
- Cobalt `#0047ab` on base `#f3f5f8`: 7.72:1
- White `#ffffff` on cobalt `#0047ab`: 8.44:1
- White `#ffffff` on navy `#0b1f3a`: 16.52:1
- Gold `#c8963f` on navy `#0b1f3a`: 6.21:1
- Border `#667085` on white `#ffffff`: 4.97:1
- Border `#667085` on base `#f3f5f8`: 4.55:1

## Conservative decisions made

- Added this README as the fourth file because the completion instructions explicitly require it after listing the three public website files.
- Used a non-sticky header so keyboard focus cannot be obscured by fixed content.
- Used solid surfaces instead of glass treatment so text and component contrast stays stable.
- Used one restrained inline SVG for the Portico mark and no other imagery.
- Used the first-deployment fact only as background context; the public copy does not claim Portico is live in production.
- Treated Section 508 and ADA Title II as posture that the accessibility approach supports, not as a legal certification.
- Made the privacy notice specific to this static website. It does not make claims about a city’s privacy practices inside Portico.
- Repeated the same contact section in the same relative position on both pages for consistent help.
- Used the supplied system font direction and limited weights to 400 and 600.
- Used one primary action in each marketing section. Other links are styled as navigation or text links.
