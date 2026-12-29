import { ChangeDetectionStrategy, Component } from '@angular/core';

@Component({
  selector: 'relay-art',
  changeDetection: ChangeDetectionStrategy.OnPush,
  host: { 'aria-hidden': 'true' },
  template: `
    <svg viewBox="0 0 340 205" fill="none">
      <defs>
        <linearGradient id="top" x1="0" y1="0" x2="1" y2="1">
          <stop stop-color="#fff"/><stop offset="1" stop-color="#70caff"/>
        </linearGradient>
        <linearGradient id="face" x1="0" y1="0" x2="1" y2=".25">
          <stop stop-color="#199bf7"/><stop offset="1" stop-color="#1052cb"/>
        </linearGradient>
        <linearGradient id="side" x1="0" y1="0" x2="1" y2=".8">
          <stop stop-color="#474bce"/><stop offset="1" stop-color="#8a86fc"/>
        </linearGradient>
        <linearGradient id="glass" x1="0" y1="0" x2=".75" y2="1">
          <stop stop-color="#a1fcff"/><stop offset=".44" stop-color="#42ddeb"/><stop offset="1" stop-color="#008bbd"/>
        </linearGradient>
        <radialGradient id="shade">
          <stop stop-color="#5474df" stop-opacity=".45"/><stop offset="1" stop-color="#727de0" stop-opacity="0"/>
        </radialGradient>
        <g id="unit" stroke-linejoin="round">
          <path d="M93 62 172 29 249 60 169 95Z" fill="url(#top)" stroke="#d9f6ff" stroke-width="4"/>
          <path d="M92 61 170 93V118L96 88Q91 86 91 81Z" fill="url(#face)"/>
          <path d="M170 93 250 59V80Q250 84 246 86L170 118Z" fill="url(#side)"/>
          <path d="m105 78 26 11" stroke="#c2f6ff" stroke-width="4" stroke-linecap="round"/>
          <circle cx="150" cy="96" r="3" fill="#73ffea"/>
        </g>
      </defs>
      <ellipse cx="177" cy="161" rx="135" ry="39" fill="url(#shade)"/>
      <g stroke="currentColor" opacity=".65">
        <ellipse cx="173" cy="130" rx="146" ry="54" transform="rotate(-10 173 130)"/>
        <path d="M7 105 135 160 305 86M58 177 292 71" stroke-dasharray="4 5"/>
      </g>
      <use href="#unit" y="62"/><use href="#unit" y="30"/><use href="#unit" y="-2"/>
      <path d="M239 94Q259 105 282 103V134Q282 165 239 187Q199 166 199 135V104Q223 105 239 94Z" fill="#0969b6"/>
      <path d="M234 91Q254 102 277 100V131Q277 162 234 184Q194 163 194 132V101Q218 102 234 91Z"
        fill="url(#glass)" stroke="#d7ffff" stroke-width="2"/>
      <path d="m216 135 13 13 26-31" stroke="white" stroke-width="8" stroke-linecap="round" stroke-linejoin="round"/>
      <circle cx="46" cy="119" r="6" fill="#32c5ed"/><circle cx="295" cy="77" r="5" fill="#7771ee"/>
    </svg>`
})
export class RelayArtComponent {}
