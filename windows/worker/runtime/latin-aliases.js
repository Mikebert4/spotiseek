// A deliberately narrow subset of Unicode CLDR's Latin-ASCII mappings.
// https://github.com/unicode-org/cldr/blob/main/common/transforms/Latin-ASCII.xml
// Other scripts and lookalike characters keep their original identities.
const replacements = Object.freeze({
  Ø: 'O', ø: 'o', Ł: 'L', ł: 'l', Æ: 'AE', æ: 'ae', Œ: 'OE', œ: 'oe',
  ß: 'ss', ẞ: 'SS', Ð: 'D', ð: 'd', Đ: 'D', đ: 'd', Þ: 'TH', þ: 'th',
  Ħ: 'H', ħ: 'h', ı: 'i', Ŋ: 'N', ŋ: 'n', Ŧ: 'T', ŧ: 't', ſ: 's',
});
const latinFold = value => String(value || '').replace(/[ØøŁłÆæŒœßẞÐðĐđÞþĦħıŊŋŦŧſ]/g, letter => replacements[letter]);
module.exports = { latinFold };
