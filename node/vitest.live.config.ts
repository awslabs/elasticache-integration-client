// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

import { defineConfig } from "vitest/config";

// `npm run test:live` uses this config. Unlike `npm test`, it fails instead of skipping when
// ELASTICACHE_CACHE_HOST or ELASTICACHE_CACHE_NAME is missing. Coverage is off because the live
// tests alone cannot reach the thresholds in vitest.config.ts.
export default defineConfig({
  test: {
    include: ["test/integ/**/*.test.ts"],
    provide: { liveTestsRequired: true },
    // The cache install connects, and each test makes several DynamoDB calls.
    testTimeout: 60_000,
    hookTimeout: 60_000,
  },
});
