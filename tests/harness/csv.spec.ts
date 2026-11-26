import { test, expect } from '@playwright/test';
import { csvRecords } from '../lib/csv.ts';

test('splits records, honouring quoted commas, newlines and escaped quotes', () => {
  const csv = 'legal_name,address\r\n"Zanivo, LLC","1 Way\nSuite 2"\r\n"Quor ""Q"" Co",x\r\n';
  expect(csvRecords(csv)).toEqual([
    ['legal_name', 'address'],
    ['Zanivo, LLC', '1 Way\nSuite 2'],
    ['Quor "Q" Co', 'x'],
  ]);
});

test('a leading BOM is not part of the first header', () => {
  expect(csvRecords('﻿legal_name\nA\n')[0]).toEqual(['legal_name']);
});
