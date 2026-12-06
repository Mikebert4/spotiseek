const search = require('../../track-search');
const { SearchPacer } = require('../../search-pacer');
class TrackSearch extends search.TrackSearch {
  constructor(client, options) { super(client, { pacer: new SearchPacer({ intervalMs: 0 }), ...options }); }
}
module.exports = { ...search, TrackSearch };
