//! Explicit style inheritance for rhwp documents. Flattened native style shapes
//! remain usable by editors that do not consume the optional relationship data.
use std::collections::{BTreeMap, BTreeSet};

use serde::{Deserialize, Serialize};
use serde_json::{Map, Value};

use super::document::Document;
use super::style::Style;

pub(crate) const STREAM: &str = "/RhwpStyleLinks";
pub(crate) const ENTRY: &str = "META-INF/rhwp-style-links.json";
pub(crate) const LIMIT: usize = 256 * 1024;

#[derive(Clone, Default, Deserialize, Serialize)]
pub(crate) struct Links(BTreeMap<String, Link>);

#[derive(Clone, Deserialize, Serialize)]
struct Link {
    parent: String,
    character: BTreeSet<String>,
    paragraph: BTreeSet<String>,
}

pub(crate) fn unique(styles: &[Style], name: &str) -> Option<usize> {
    let mut matches = styles
        .iter()
        .enumerate()
        .filter(|(_, s)| s.local_name == name);
    let (index, _) = matches.next()?;
    matches.next().is_none().then_some(index)
}

fn property_group(key: &str) -> &str {
    if key.starts_with("border") || key.starts_with("fill") {
        "border"
    } else if key.starts_with("tab") {
        "tabs"
    } else if key.starts_with("lineSpacing") {
        "lineSpacing"
    } else {
        key
    }
}

pub(crate) fn modifications(value: &str) -> Map<String, Value> {
    serde_json::from_str(value).unwrap_or_default()
}

impl Links {
    pub(crate) fn bytes(doc: &Document) -> Option<&[u8]> {
        doc.extra_streams
            .iter()
            .find(|(path, _)| path == STREAM)
            .map(|(_, data)| data.as_slice())
            .filter(|b| b.len() <= LIMIT)
    }

    pub(crate) fn read(doc: &Document) -> Self {
        Self::bytes(doc)
            .and_then(|bytes| serde_json::from_slice(bytes).ok())
            .unwrap_or_default()
    }

    pub(crate) fn write(&self, doc: &mut Document) -> bool {
        let bytes = serde_json::to_vec(self).expect("style links are JSON strings");
        if bytes.len() > LIMIT {
            return false;
        }
        doc.extra_streams.retain(|(path, _)| path != STREAM);
        if !self.0.is_empty() {
            doc.extra_streams.push((STREAM.into(), bytes));
        }
        true
    }

    pub(crate) fn link(&mut self, child: &str, parent: &str) {
        self.0.insert(
            child.into(),
            Link {
                parent: parent.into(),
                character: BTreeSet::new(),
                paragraph: BTreeSet::new(),
            },
        );
    }

    pub(crate) fn parent(&self, child: &str) -> Option<&str> {
        self.0.get(child).map(|link| link.parent.as_str())
    }

    pub(crate) fn remove(&mut self, name: &str) {
        self.0
            .retain(|child, link| child != name && link.parent != name);
    }

    pub(crate) fn rename(&mut self, old: &str, new: &str) {
        if let Some(link) = self.0.remove(old) {
            self.0.insert(new.into(), link);
        }
        for link in self.0.values_mut() {
            if link.parent == old {
                link.parent = new.into();
            }
        }
    }

    pub(crate) fn updates(
        &mut self,
        styles: &[Style],
        root: usize,
        chars: Map<String, Value>,
        paras: Map<String, Value>,
    ) -> Vec<(u32, String, String)> {
        let mut result = Vec::new();
        let mut pending = vec![(root, chars, paras)];
        let mut visited = BTreeSet::new();
        while let Some((id, chars, paras)) = pending.pop() {
            let name = &styles[id].local_name;
            if !visited.insert(id) || unique(styles, name) != Some(id) {
                continue;
            }
            if root == id {
                if let Some(link) = self.0.get_mut(name) {
                    link.character
                        .extend(chars.keys().map(|k| property_group(k).to_string()));
                    link.paragraph
                        .extend(paras.keys().map(|k| property_group(k).to_string()));
                }
            } else {
                result.push((
                    id as u32,
                    Value::Object(chars.clone()).to_string(),
                    Value::Object(paras.clone()).to_string(),
                ));
            }
            for (child, link) in &self.0 {
                if &link.parent != name {
                    continue;
                }
                let Some(index) = unique(styles, child) else {
                    continue;
                };
                if styles[index].style_type != styles[id].style_type {
                    continue;
                }
                let inherited = |input: &Map<String, Value>,
                                 excluded: &BTreeSet<String>|
                 -> Map<String, Value> {
                    input
                        .iter()
                        .filter(|(key, _)| !excluded.contains(property_group(key)))
                        .map(|(key, value)| (key.clone(), value.clone()))
                        .collect()
                };
                let next_chars = inherited(&chars, &link.character);
                let next_paras = inherited(&paras, &link.paragraph);
                if !next_chars.is_empty() || !next_paras.is_empty() {
                    pending.push((index, next_chars, next_paras));
                }
            }
        }
        result
    }
}
