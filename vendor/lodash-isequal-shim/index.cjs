"use strict";

// Official replacement recommended by the deprecated lodash.isequal package:
// "This package is deprecated. Use require('node:util').isDeepStrictEqual instead."
const { isDeepStrictEqual } = require("node:util");

module.exports = isDeepStrictEqual;
