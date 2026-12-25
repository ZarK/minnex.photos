// Small line glyphs shared by facets and the scrubber. 16×16 grid, 1.4 stroke, currentColor.
const svg = (body, cls = 'glyph') =>
  `<svg class="${cls}" viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.4" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">${body}</svg>`;

export const GLYPHS = {
  // Source kinds
  phone: svg('<rect x="4.5" y="1.5" width="7" height="13" rx="1.6"/><path d="M7 12.2h2"/>'),
  camera: svg('<path d="M2 5.5h3l1.2-2h3.6l1.2 2h3v7.5H2z"/><circle cx="8" cy="9.1" r="2.4"/>'),
  action: svg('<rect x="2.5" y="3.5" width="11" height="9" rx="1.4"/><circle cx="9.6" cy="8" r="2.5"/><path d="M4.5 6h1.5"/>'),
  scan: svg('<rect x="3" y="2" width="10" height="12" rx="0.6"/><rect x="4.6" y="3.6" width="6.8" height="6.4"/>'),
  tablet: svg('<rect x="2.5" y="2.5" width="11" height="11" rx="1.6"/><path d="M7.2 11.4h1.6"/>'),
  other: svg('<circle cx="8" cy="8" r="5.5"/><circle cx="8" cy="8" r="1" fill="currentColor"/>'),
  // Details
  burst: svg('<rect x="2" y="5" width="8" height="8" rx="0.8"/><path d="M4.5 3h8a1 1 0 0 1 1 1v8"/><path d="M7 1.2h6.8"/>'),
  copies: svg('<rect x="2" y="5" width="8.5" height="8.5" rx="0.8"/><rect x="5.5" y="2" width="8.5" height="8.5" rx="0.8"/>'),
  gps: svg('<path d="M8 14.5s4.5-4.4 4.5-8.1a4.5 4.5 0 0 0-9 0c0 3.7 4.5 8.1 4.5 8.1z"/><circle cx="8" cy="6.4" r="1.6"/>'),
  nameRegion: svg('<rect x="2" y="2" width="12" height="12" rx="1.5" stroke-dasharray="2.4 1.8"/><circle cx="8" cy="6.6" r="1.7"/><path d="M5.2 11.4c.6-1.4 1.6-2.1 2.8-2.1s2.2.7 2.8 2.1"/>'),
  portrait: svg('<rect x="4.5" y="2" width="7" height="12" rx="0.8"/>'),
  landscape: svg('<rect x="2" y="4.5" width="12" height="7" rx="0.8"/>'),
  pano: svg('<rect x="0.8" y="6" width="14.4" height="4.4" rx="0.8"/>'),
  square: svg('<rect x="3" y="3" width="10" height="10" rx="0.8"/>'),
  // Capture
  live: svg('<circle cx="8" cy="8" r="1.7"/><circle cx="8" cy="8" r="4"/><circle cx="8" cy="8" r="6.4" stroke-dasharray="0.9 1.5"/>'),
  selfie: svg('<rect x="4.5" y="1.5" width="7" height="13" rx="1.6"/><circle cx="8" cy="3.9" r="0.6" fill="currentColor"/><circle cx="8" cy="8.3" r="1.6"/><path d="M5.8 12.4c.4-1.3 1.2-1.9 2.2-1.9s1.8.6 2.2 1.9"/>'),
  portraitMode: svg('<circle cx="8" cy="8" r="6.3"/><circle cx="8" cy="6.6" r="1.9"/><path d="M4.6 12.4c.7-1.9 1.9-2.8 3.4-2.8s2.7.9 3.4 2.8"/>'),
  night: svg('<path d="M12.6 10.2A5.6 5.6 0 0 1 5.8 3.4a5.6 5.6 0 1 0 6.8 6.8z"/>'),
  hdr: svg('<circle cx="8" cy="8" r="5.6"/><path d="M8 2.4a5.6 5.6 0 0 1 0 11.2z" fill="currentColor" stroke="none"/>'),
  macro: svg('<path d="M8 14.5V8.2"/><path d="M8 8.2c-2.6 0-4-1.9-4-4.7 1.6 0 3.1.8 4 2 .9-1.2 2.4-2 4-2 0 2.8-1.4 4.7-4 4.7z"/><path d="M8 11.8c1-1.3 2.6-1.6 4-1.2"/>'),
  longexp: svg('<path d="M1.8 11.5c3.4-4.3 6.8-5.6 10.2-6.4"/><path d="M1.8 13.6c3.6-3.2 7-4.3 10.4-4.8" opacity="0.55"/><circle cx="13" cy="5" r="1.3" fill="currentColor"/>'),
  flash: svg('<path d="M9.2 1.5 3.8 9h4l-1 5.5 5.4-7.5h-4z"/>'),
  raw: svg('<rect x="2.5" y="2.5" width="11" height="11" rx="1.2"/><path d="M6.2 2.5v11M9.8 2.5v11M2.5 6.2h11M2.5 9.8h11"/>'),
  spatial: svg('<circle cx="5.8" cy="8" r="3.6"/><circle cx="10.2" cy="8" r="3.6"/>'),
  video: svg('<rect x="1.5" y="4" width="9.5" height="8" rx="1.3"/><path d="M11 7l3.5-2v6L11 9z"/>'),
  slomo: svg('<circle cx="8" cy="8" r="6" stroke-dasharray="0.8 1.9"/><path d="M6.8 5.6v4.8l3.6-2.4z"/>'),
  timelapse: svg('<circle cx="8" cy="8" r="6" stroke-dasharray="2.6 1.6"/><path d="M8 5v3l2 1.4"/>'),
  cinematic: svg('<rect x="1.5" y="4" width="9.5" height="8" rx="1.3"/><path d="M11 7l3.5-2v6L11 9z"/><circle cx="6.2" cy="8" r="1.6"/>'),
  screenrec: svg('<rect x="1.5" y="2.5" width="13" height="9" rx="1"/><path d="M5.5 14h5"/><circle cx="8" cy="7" r="1.8" fill="currentColor"/>'),
  screenshot: svg('<rect x="1.5" y="2.5" width="13" height="9" rx="1"/><path d="M5.5 14h5"/><path d="M4 5.5V4.4h1.4M12 5.5V4.4h-1.4M4 8.5v1.1h1.4M12 8.5v1.1h-1.4"/>'),
  social: svg('<path d="M2.5 3.5h11v7.5H7l-3 2.5v-2.5H2.5z"/><path d="M8 9s-2.2-1.3-2.2-2.8c0-.8.6-1.3 1.2-1.3.5 0 .8.3 1 .6.2-.3.5-.6 1-.6.6 0 1.2.5 1.2 1.3C10.2 7.7 8 9 8 9z"/>'),
  // Weather
  wxClear: svg('<circle cx="8" cy="8" r="3"/><path d="M8 1.5v1.6M8 12.9v1.6M1.5 8h1.6M12.9 8h1.6M3.4 3.4l1.1 1.1M11.5 11.5l1.1 1.1M3.4 12.6l1.1-1.1M11.5 4.5l1.1-1.1"/>'),
  wxCloudy: svg('<path d="M4.6 12.5h7a2.9 2.9 0 0 0 .3-5.8 4 4 0 0 0-7.6.9 2.5 2.5 0 0 0 .3 4.9z"/>'),
  wxFog: svg('<path d="M2.5 6h11M1.5 8.5h13M3 11h10M5 13.5h6"/>'),
  wxRain: svg('<path d="M4.6 9.5h7a2.7 2.7 0 0 0 .3-5.4 3.8 3.8 0 0 0-7.2.8 2.3 2.3 0 0 0-.1 4.6z"/><path d="M5.5 11.5l-.8 2M8.3 11.5l-.8 2M11.1 11.5l-.8 2"/>'),
  wxSnow: svg('<path d="M8 1.5v13M2.4 4.8l11.2 6.4M2.4 11.2l11.2-6.4"/><path d="M6.4 2.6 8 4.2l1.6-1.6M6.4 13.4 8 11.8l1.6 1.6"/>'),
  wxThunder: svg('<path d="M4.6 9h7a2.7 2.7 0 0 0 .3-5.4 3.8 3.8 0 0 0-7.2.8A2.3 2.3 0 0 0 4.6 9z"/><path d="M8.6 9.5 7 12h2l-1.4 2.6"/>'),
  wxUnknown: svg('<path d="M9 9.8V3a1 1 0 0 0-2 0v6.8a2.4 2.4 0 1 0 2 0z"/>'),
  // Navigation
  navLibrary: svg('<rect x="3.5" y="4.5" width="10" height="9" rx="1"/><path d="M2 11.5V3.5a1 1 0 0 1 1-1h8.5"/><path d="M5 11.5l2.5-2.7 1.8 1.8 1.4-1.4 2.3 2.3"/>'),
  navPeople: svg('<circle cx="6" cy="5.5" r="2.3"/><path d="M1.8 13.5c.4-2.5 2.2-3.8 4.2-3.8s3.8 1.3 4.2 3.8"/><circle cx="11.4" cy="6.2" r="1.8"/><path d="M11 9.8c1.7 0 3 1 3.3 3"/>'),
  navAlbums: svg('<rect x="3.5" y="1.5" width="10" height="12" rx="1"/><path d="M3.5 4H2.5v10.5h9V13.5"/><path d="M6.5 5h4M6.5 7.5h4"/>'),
  navPlaces: svg('<path d="M8 14.5s4.5-4.4 4.5-8.1a4.5 4.5 0 0 0-9 0c0 3.7 4.5 8.1 4.5 8.1z"/><circle cx="8" cy="6.4" r="1.6"/>'),
  navEvents: svg('<rect x="2" y="3" width="12" height="11" rx="1.2"/><path d="M2 6.5h12M5.5 1.5v3M10.5 1.5v3"/><path d="M5 9.5h2M9 9.5h2M5 11.8h2"/>'),
  navTidy: svg('<path d="M10.8 1.8 7.4 7.6"/><path d="M5.2 7l4.4 2.6-1.3 2.2c-.9 1.5-2.4 2.3-4 2.3H2.2l1.4-2.4"/><path d="M5.2 7c1.2-.4 2.4-.2 3.5.4s1.4 1.4 1 2.2"/><path d="M12.4 10.6h2.1M13.4 9.6v2.1M11.6 13.3h1.4"/>'),
  navIncoming: svg('<path d="M2 9.5l1.8-6h8.4l1.8 6v3.5a1 1 0 0 1-1 1H3a1 1 0 0 1-1-1z"/><path d="M2 9.5h3.2l.8 1.6h4l.8-1.6H14"/><path d="M8 3.5v4.5M6.2 6.2 8 8l1.8-1.8"/>'),
  navActivity: svg('<path d="M1.5 8.5h2.8l1.6-4.2 3 8.2 1.7-4h3.9"/>'),
  navSettings: svg('<path d="M2 4.5h7M12.5 4.5H14M2 11.5h1.5M7 11.5h7"/><circle cx="10.75" cy="4.5" r="1.75"/><circle cx="5.25" cy="11.5" r="1.75"/>'),
  panelFilters: svg('<rect x="1.5" y="2.5" width="13" height="11" rx="1.2"/><path d="M5.5 2.5v11"/><path d="M3 5.5h1M3 7.5h1M3 9.5h1"/>'),
  panelFacets: svg('<rect x="1.5" y="2.5" width="13" height="11" rx="1.2"/><path d="M1.5 6.5h13"/><path d="M4 4.5h2M8 4.5h4"/>'),
  search: svg('<circle cx="7" cy="7" r="4.5"/><path d="M10.3 10.3 14 14"/>'),
  viewControls: svg('<path d="M2 4h2M7 4h7M2 8h7M12 8h2M2 12h3M8 12h6"/><circle cx="5.5" cy="4" r="1.5"/><circle cx="10.5" cy="8" r="1.5"/><circle cx="6.5" cy="12" r="1.5"/>'),
  // Layouts and sort
  layoutYears: svg('<rect x="1.5" y="2" width="13" height="5.5" rx="0.8"/><rect x="1.5" y="9" width="13" height="5.5" rx="0.8"/>'),
  layoutMonths: svg('<rect x="1.5" y="2" width="6" height="5.5" rx="0.7"/><rect x="8.5" y="2" width="6" height="5.5" rx="0.7"/><rect x="1.5" y="9" width="6" height="5.5" rx="0.7"/><rect x="8.5" y="9" width="6" height="5.5" rx="0.7"/>'),
  layoutDays: svg('<path d="M2 3h6"/><rect x="2" y="5.5" width="5" height="3.5" rx="0.5"/><rect x="8.5" y="5.5" width="5.5" height="3.5" rx="0.5"/><path d="M2 11h6"/><rect x="2" y="13" width="7" height="1.5" rx="0.5"/>'),
  layoutFlow: svg('<rect x="1.5" y="2.5" width="5" height="4.5" rx="0.5"/><rect x="8" y="2.5" width="6.5" height="4.5" rx="0.5"/><rect x="1.5" y="9" width="7" height="4.5" rx="0.5"/><rect x="10" y="9" width="4.5" height="4.5" rx="0.5"/>'),
  layoutGrid: svg('<rect x="1.5" y="1.5" width="3.4" height="3.4" rx="0.4"/><rect x="6.3" y="1.5" width="3.4" height="3.4" rx="0.4"/><rect x="11.1" y="1.5" width="3.4" height="3.4" rx="0.4"/><rect x="1.5" y="6.3" width="3.4" height="3.4" rx="0.4"/><rect x="6.3" y="6.3" width="3.4" height="3.4" rx="0.4"/><rect x="11.1" y="6.3" width="3.4" height="3.4" rx="0.4"/><rect x="1.5" y="11.1" width="3.4" height="3.4" rx="0.4"/><rect x="6.3" y="11.1" width="3.4" height="3.4" rx="0.4"/><rect x="11.1" y="11.1" width="3.4" height="3.4" rx="0.4"/>'),
  sort: svg('<path d="M4.5 2.5v11M2.5 11.5l2 2 2-2M11.5 13.5v-11M9.5 4.5l2-2 2 2"/>'),
  sortAsc: svg('<path d="M8 13V3M4.5 6.5 8 3l3.5 3.5"/>'),
  sortDesc: svg('<path d="M8 3v10M4.5 9.5 8 13l3.5-3.5"/>'),
  // Photo size
  gridSmall: svg('<rect x="1.5" y="1.5" width="3.4" height="3.4" rx="0.5"/><rect x="6.3" y="1.5" width="3.4" height="3.4" rx="0.5"/><rect x="11.1" y="1.5" width="3.4" height="3.4" rx="0.5"/><rect x="1.5" y="6.3" width="3.4" height="3.4" rx="0.5"/><rect x="6.3" y="6.3" width="3.4" height="3.4" rx="0.5"/><rect x="11.1" y="6.3" width="3.4" height="3.4" rx="0.5"/><rect x="1.5" y="11.1" width="3.4" height="3.4" rx="0.5"/><rect x="6.3" y="11.1" width="3.4" height="3.4" rx="0.5"/><rect x="11.1" y="11.1" width="3.4" height="3.4" rx="0.5"/>', 'glyph thin'),
  photoLarge: svg('<rect x="1" y="2.5" width="14" height="11" rx="1.2"/><path d="M1.5 12l4-4.2 3 3 2-2 4 3.6"/><circle cx="11" cy="6" r="1.3"/>'),
};

export const DETAIL_GLYPH = {
  't:burst': 'burst', 't:scan': 'scan', 't:copies': 'copies', 't:gps': 'gps',
  'h:portrait': 'portrait', 'h:square': 'square', 'h:landscape': 'landscape', 'h:pano': 'pano',
};
export const DETAIL_SHORT = {
  't:burst': 'Bursts', 't:scan': 'Scans', 't:copies': 'Copies', 't:gps': 'GPS',
  'h:portrait': 'Portrait', 'h:square': 'Square', 'h:landscape': 'Landscape', 'h:pano': 'Panorama',
};
// Capture facets: [dimension, node, glyph, short label]. Zoom steps draw their number instead of a glyph.
export const CAPTURE_TILES = [
  ['capture', 'm:live', 'live', 'Live'], ['capture', 'm:motion', 'live', 'Motion'], ['file', 'x:video', 'video', 'Videos'],
  ['camera', 'c:front', 'selfie', 'Selfies'], ['camera', 'z:0.5', '0.5×', 'Ultra wide'], ['camera', 'z:2', '2×', 'Zoom'],
  ['camera', 'z:3', '3×', 'Zoom'], ['camera', 'z:5', '5×', 'Zoom'], ['capture', 'm:portrait', 'portraitMode', 'Portrait'],
  ['capture', 'm:night', 'night', 'Night'], ['capture', 'm:panorama', 'pano', 'Panorama'], ['capture', 'm:macro', 'macro', 'Macro'],
  ['capture', 'm:hdr', 'hdr', 'HDR'], ['capture', 'm:slomo', 'slomo', 'Slo-mo'], ['capture', 'm:timelapse', 'timelapse', 'Time-lapse'],
  ['capture', 'm:cinematic', 'cinematic', 'Cinematic'], ['capture', 'm:spatial', 'spatial', 'Spatial'], ['capture', 'm:proraw', 'raw', 'ProRAW'],
  ['capture', 'm:raw', 'raw', 'RAW'], ['capture', 'm:longexposure', 'longexp', 'Long exp.'], ['origin', 'n:screenshot', 'screenshot', 'Screenshots'],
  ['capture', 'm:screenrec', 'screenrec', 'Recordings'], ['origin', 'n:social', 'social', 'From apps'], ['capture', 'm:flash', 'flash', 'Flash'],
];
export const captureGlyph = (g) => GLYPHS[g] ?? `<span class="zg">${g}</span>`;
// The handle of something the viewer moves by hand: six dots on an 8×12 grid.
export const GRIP = '<svg viewBox="0 0 8 12" aria-hidden="true"><g fill="currentColor"><circle cx="2" cy="2" r="1"/><circle cx="6" cy="2" r="1"/><circle cx="2" cy="6" r="1"/><circle cx="6" cy="6" r="1"/><circle cx="2" cy="10" r="1"/><circle cx="6" cy="10" r="1"/></g></svg>';
export const KIND_GLYPH ={ phone: 'phone', camera: 'camera', action: 'action', scan: 'scan', tablet: 'tablet', other: 'other' };
