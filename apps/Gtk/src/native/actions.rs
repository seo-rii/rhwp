//! The editing menu shared by the desktop apps: `apps/Shared/editing-actions.json`.
//!
//! Each entry says what to read, which values to ask for and which Native
//! command to send. This module only fills in values; it draws nothing and
//! sends nothing. `editing-actions.cases.json` holds cases every app checks.

use serde::Deserialize;
use serde_json::{Map, Value, json};
use std::collections::BTreeMap;
use std::sync::OnceLock;

const HWPUNIT_PER_MM: f64 = 7200.0 / 25.4;
const LANGUAGES: usize = 7;

#[derive(Deserialize)]
pub struct Catalog {
    pub choices: Map<String, Value>,
    pub menus: Vec<Menu>,
    actions: BTreeMap<String, Action>,
}

#[derive(Deserialize)]
pub struct Menu {
    pub id: String,
    /// `None` separates groups.
    pub actions: Vec<Option<String>>,
}

#[derive(Clone, Copy, Debug, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub enum Needs {
    Caret,
    Selection,
    Cell,
    Body,
    Story,
    Page,
    Object,
    Objects,
}

#[derive(Deserialize)]
pub struct Action {
    pub label: String,
    #[serde(default)]
    pub keys: Vec<String>,
    pub needs: Needs,
    pub capability: String,
    /// The entry applies only where this scope path holds a value.
    pub when: Option<String>,
    pub pick: Option<Pick>,
    pub read: Option<Value>,
    /// Told to the user when the object at `at` does not exist.
    pub missing: Option<String>,
    #[serde(flatten)]
    pub inputs: Inputs,
    pub repeat: Option<Repeat>,
    pub send: Option<Value>,
    #[serde(default)]
    pub buttons: Vec<Button>,
    pub done: Option<String>,
}

#[derive(Deserialize)]
pub struct Pick {
    pub read: Value,
    pub rows: String,
    pub label: Vec<String>,
    pub empty: String,
}

#[derive(Deserialize)]
pub struct Repeat {
    pub rows: String,
    pub id: String,
    pub label: String,
    pub value: String,
    pub empty: String,
}

#[derive(Deserialize)]
pub struct Button {
    pub label: String,
    pub send: Value,
    #[serde(default)]
    pub destructive: bool,
}

#[derive(Deserialize)]
pub struct Inputs {
    pub at: Option<String>,
    base: Option<Value>,
    #[serde(default)]
    fields: Vec<Field>,
    /// Steers the command and is not part of the edited object.
    #[serde(default)]
    extra: Vec<Field>,
}

impl Inputs {
    pub fn is_empty(&self) -> bool {
        self.fields.is_empty() && self.extra.is_empty()
    }
}

#[derive(Clone, Copy, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub enum FieldKind {
    Text,
    Lines,
    Number,
    Check,
    Choice,
    Color,
    Chart,
}

#[derive(Clone, Deserialize)]
pub struct Field {
    key: String,
    pub label: String,
    #[serde(rename = "type")]
    pub kind: FieldKind,
    unit: Option<Value>,
    pub min: Option<f64>,
    pub max: Option<f64>,
    #[serde(default, deserialize_with = "present")]
    value: Option<Value>,
    at: Option<String>,
    #[serde(default)]
    with: Map<String, Value>,
    choices: Option<Value>,
    /// Left out of the dialog when the object has no such value.
    #[serde(default)]
    optional: bool,
}

/// Tells an explicit `null` from an absent value.
fn present<'de, D: serde::Deserializer<'de>>(source: D) -> Result<Option<Value>, D::Error> {
    Value::deserialize(source).map(Some)
}

impl Field {
    fn unit(&self) -> f64 {
        match &self.unit {
            Some(Value::String(_)) => HWPUNIT_PER_MM,
            Some(unit) => unit.as_f64().unwrap_or(1.0),
            None => 1.0,
        }
    }

    /// The stored value and the text of each choice.
    pub fn items<'a>(&'a self, choices: &'a Map<String, Value>) -> Vec<(&'a Value, &'a str)> {
        let listed = match &self.choices {
            Some(Value::String(name)) => choices.get(name),
            listed => listed.as_ref(),
        };
        listed
            .and_then(Value::as_array)
            .into_iter()
            .flatten()
            .map(|item| (&item[0], item[1].as_str().unwrap_or_default()))
            .collect()
    }

    fn keeps_empty_text(&self) -> bool {
        matches!(self.kind, FieldKind::Text | FieldKind::Lines)
    }
}

pub fn catalog() -> &'static Catalog {
    static CATALOG: OnceLock<Catalog> = OnceLock::new();
    CATALOG.get_or_init(|| {
        serde_json::from_str(include_str!("../../../Shared/editing-actions.json"))
            .expect("apps/Shared/editing-actions.json is part of this build")
    })
}

impl Catalog {
    pub fn action(&self, name: &str) -> Option<&Action> {
        self.actions.get(name)
    }

    pub fn iter(&self) -> impl Iterator<Item = (&str, &Action)> {
        self.actions
            .iter()
            .map(|(name, action)| (name.as_str(), action))
    }
}

/// Follows a dotted path. A number indexes a list and an empty path is the value itself.
pub fn walk<'a>(value: &'a Value, path: &str) -> Option<&'a Value> {
    if path.is_empty() {
        return Some(value);
    }
    path.split('.').try_fold(value, |value, part| match value {
        Value::Array(list) => list.get(part.parse::<usize>().ok()?),
        Value::Object(map) => map.get(part),
        _ => None,
    })
}

/// Writes a dotted path, creating lists for numbers. `*` writes all language slots.
fn store(root: &mut Value, path: &str, value: &Value) {
    let (head, rest) = path.split_once('.').unwrap_or((path, ""));
    let parts = if head == "*" {
        (0..LANGUAGES).map(|slot| slot.to_string()).collect()
    } else {
        vec![head.to_owned()]
    };
    for part in parts {
        let slot = match root {
            Value::Array(list) => {
                let Ok(at) = part.parse::<usize>() else {
                    return;
                };
                if list.len() <= at {
                    list.resize(at + 1, Value::Null);
                }
                &mut list[at]
            }
            Value::Object(map) => map.entry(part).or_insert(Value::Null),
            _ => return,
        };
        if rest.is_empty() {
            *slot = value.clone();
            continue;
        }
        if slot.is_null() {
            *slot = if rest.starts_with(|c: char| c.is_ascii_digit() || c == '*') {
                json!([])
            } else {
                json!({})
            };
        }
        store(slot, rest, value);
    }
}

fn is_blank(value: &Value) -> bool {
    match value {
        Value::Null => true,
        Value::String(text) => text.is_empty(),
        Value::Object(map) => map.is_empty(),
        Value::Array(list) => list.is_empty(),
        _ => false,
    }
}

/// A `$path` had nothing to send, for example because no value was changed.
#[derive(Debug, PartialEq, Eq)]
pub struct Missing;

/// Fills `$path` strings. `$path?` drops the key when the value is missing or empty.
pub fn evaluate(template: &Value, scope: &Value) -> Result<Value, Missing> {
    Ok(fill(template, scope)?.unwrap_or(Value::Null))
}

fn fill(template: &Value, scope: &Value) -> Result<Option<Value>, Missing> {
    Ok(Some(match template {
        Value::String(text) if text.starts_with('$') => {
            let path = &text[1..];
            if let Some(path) = path.strip_suffix('?') {
                let empty_list = |value: &&Value| matches!(value, Value::Array(_));
                return Ok(walk(scope, path)
                    .filter(|value| !is_blank(value) || empty_list(value))
                    .cloned());
            }
            let value = walk(scope, path).ok_or(Missing)?;
            if path.starts_with("changes") && is_blank(value) {
                return Err(Missing);
            }
            value.clone()
        }
        Value::Object(map) => {
            let mut filled = Map::new();
            for (key, item) in map {
                if let Some(item) = fill(item, scope)? {
                    filled.insert(key.clone(), item);
                }
            }
            Value::Object(filled)
        }
        Value::Array(list) => Value::Array(
            list.iter()
                .map(|item| fill(item, scope).map(|item| item.unwrap_or(Value::Null)))
                .collect::<Result<_, _>>()?,
        ),
        value => value.clone(),
    }))
}

/// The text an input starts with. Mixed and missing values start empty.
fn show(field: &Field, value: &Value, choices: &Map<String, Value>, scope: &Value) -> String {
    if field.kind == FieldKind::Choice {
        return field
            .items(choices)
            .iter()
            .position(|(item, _)| evaluate(item, scope).as_ref() == Ok(value))
            .map(|at| at.to_string())
            .unwrap_or_default();
    }
    if value.is_null() {
        return String::new();
    }
    match field.kind {
        FieldKind::Check => (value == &Value::Bool(true)).to_string(),
        FieldKind::Number => {
            let text = format!("{:.2}", value.as_f64().unwrap_or(0.0) / field.unit());
            let text = text.trim_end_matches('0').trim_end_matches('.');
            if text.is_empty() || text == "-0" {
                "0".into()
            } else {
                text.into()
            }
        }
        FieldKind::Chart => show_chart(value),
        _ => value.as_str().unwrap_or_default().into(),
    }
}

/// A chart is one table: series names in the first row, then a label and values per row.
fn show_chart(data: &Value) -> String {
    let series = data["series"].as_array().map_or(&[][..], Vec::as_slice);
    let cells = |item: &Value| item["values"].as_array().cloned().unwrap_or_default();
    let count = series
        .iter()
        .map(|item| cells(item).len())
        .max()
        .unwrap_or(0);
    let mut rows = vec![
        std::iter::once("")
            .chain(
                series
                    .iter()
                    .map(|item| item["name"].as_str().unwrap_or("")),
            )
            .collect::<Vec<_>>()
            .join("\t"),
    ];
    for row in 0..count {
        let label = data["labels"][row]
            .as_str()
            .map_or_else(|| (row + 1).to_string(), str::to_owned);
        rows.push(
            std::iter::once(label)
                .chain(
                    series
                        .iter()
                        .map(|item| item["values"][row].as_str().unwrap_or("").to_owned()),
                )
                .collect::<Vec<_>>()
                .join("\t"),
        );
    }
    rows.join("\n")
}

fn parse_chart(text: &str, original: &Value) -> Option<Value> {
    let rows: Vec<Vec<&str>> = text
        .trim_end_matches('\n')
        .split('\n')
        .map(|line| line.split('\t').collect())
        .collect();
    let width = rows[0].len();
    if width < 2 || rows.len() < 2 || rows.iter().any(|row| row.len() != width) {
        return None;
    }
    let series: Vec<_> = (1..width)
        .map(|at| {
            // A series without a name keeps none; the chart numbers it by itself.
            let unnamed = original["series"]
                .get(at - 1)
                .is_some_and(|item| item["name"].is_null());
            json!({
                "name": if unnamed { None } else { Some(rows[0][at]) },
                "values": rows[1..].iter().map(|row| row[at]).collect::<Vec<_>>(),
            })
        })
        .collect();
    let mut data = json!({"series": series});
    if original["labels"]
        .as_array()
        .is_some_and(|labels| !labels.is_empty())
    {
        data["labels"] = rows[1..].iter().map(|row| row[0]).collect();
    }
    Some(data)
}

fn parse_number(field: &Field, text: &str) -> Option<Value> {
    let digits = |text: &str| !text.is_empty() && text.bytes().all(|b| b.is_ascii_digit());
    let unsigned = text.strip_prefix('-').unwrap_or(text);
    let plain = match unsigned.split_once('.') {
        Some((whole, fraction)) => digits(whole) && digits(fraction),
        None => digits(unsigned),
    };
    let number: f64 = plain.then(|| text.parse().ok())??;
    if field.min.is_some_and(|min| number < min) || field.max.is_some_and(|max| number > max) {
        return None;
    }
    // Halves round away from zero, as they do in the other apps.
    Some(((number * field.unit()).round() as i64).into())
}

fn parse(
    field: &Field,
    text: &str,
    choices: &Map<String, Value>,
    scope: &Value,
    original: &Value,
) -> Option<Value> {
    match field.kind {
        FieldKind::Choice => {
            let items = field.items(choices);
            evaluate(items.get(text.parse::<usize>().ok()?)?.0, scope).ok()
        }
        FieldKind::Check => Some((text == "true").into()),
        FieldKind::Number => parse_number(field, text),
        FieldKind::Color => {
            let hex = text.strip_prefix('#')?;
            (hex.len() == 6 && hex.bytes().all(|b| b.is_ascii_hexdigit())).then(|| text.into())
        }
        FieldKind::Chart => parse_chart(text, original),
        FieldKind::Text | FieldKind::Lines => Some(text.into()),
    }
}

/// One dialog. `texts` starts as shown to the user and is what the user may change.
pub struct Form<'a> {
    choices: &'a Map<String, Value>,
    scope: Value,
    base: Value,
    pub fields: Vec<&'a Field>,
    extra_from: usize,
    initial: Vec<Value>,
    shown: Vec<String>,
    pub texts: Vec<String>,
}

impl<'a> Form<'a> {
    pub fn new(inputs: &'a Inputs, choices: &'a Map<String, Value>, scope: Value) -> Self {
        let base = match &inputs.at {
            Some(path) => walk(&scope, path).cloned(),
            None => inputs.base.clone(),
        }
        .filter(|base| !base.is_null())
        .unwrap_or_else(|| json!({}));
        let has = |field: &&Field| !field.optional || walk(&base, &field.key).is_some();
        let mut fields: Vec<_> = inputs.fields.iter().filter(has).collect();
        let extra_from = fields.len();
        fields.extend(&inputs.extra);
        let initial: Vec<_> = fields
            .iter()
            .map(|field| {
                let at = field.at.as_deref().unwrap_or(&field.key);
                let read = match at.strip_prefix('$') {
                    Some(path) => walk(&scope, path),
                    None => walk(&base, at),
                };
                read.filter(|value| !value.is_null())
                    .cloned()
                    .or_else(|| evaluate(field.value.as_ref()?, &scope).ok())
                    .unwrap_or(Value::Null)
            })
            .collect();
        let shown: Vec<_> = fields
            .iter()
            .zip(&initial)
            .map(|(field, value)| show(field, value, choices, &scope))
            .collect();
        Self {
            extra_from,
            texts: shown.clone(),
            choices,
            scope,
            base,
            fields,
            initial,
            shown,
        }
    }

    /// The scope with `values`, `changes` and `merged`, or the label of the first input
    /// that cannot be read. Text left as shown keeps the exact value it came from.
    pub fn result(&self) -> Result<Value, &'a str> {
        let (mut values, mut changes) = (json!({}), json!({}));
        let mut merged = self.base.clone();
        for (at, field) in self.fields.iter().enumerate() {
            let (text, initial) = (&self.texts[at], &self.initial[at]);
            let changed = *text != self.shown[at];
            let value = if changed && (!text.is_empty() || field.keeps_empty_text()) {
                parse(field, text, self.choices, &self.scope, initial).ok_or(&*field.label)?
            } else if changed {
                // An input emptied by the user asks for nothing.
                continue;
            } else if !initial.is_null() {
                initial.clone()
            } else {
                if field.keeps_empty_text() {
                    store(&mut values, &field.key, &"".into());
                }
                continue;
            };
            store(&mut values, &field.key, &value);
            if at >= self.extra_from {
                continue;
            }
            store(&mut merged, &field.key, &value);
            if changed {
                store(&mut changes, &field.key, &value);
                for (key, extra) in &field.with {
                    store(&mut changes, key, extra);
                }
            }
        }
        let mut scope = self.scope.clone();
        scope["values"] = values;
        scope["changes"] = changes;
        scope["merged"] = merged;
        Ok(scope)
    }
}

/// `Mod+Shift+Enter` in the shared list is `<Primary><Shift>Return` in GTK.
pub fn accelerator(keys: &str) -> String {
    keys.split('+')
        .map(|key| match key {
            "Mod" => "<Primary>".into(),
            "Alt" | "Shift" => format!("<{key}>"),
            "Enter" => "Return".into(),
            "Space" => "space".into(),
            key if key.len() == 1 => key.to_ascii_lowercase(),
            key => key.into(),
        })
        .collect()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[derive(Deserialize)]
    struct Cases {
        choices: Map<String, Value>,
        evaluate: Vec<Evaluation>,
        forms: Vec<FormCase>,
    }

    #[derive(Deserialize)]
    struct Evaluation {
        scope: Value,
        template: Value,
        #[serde(default, deserialize_with = "present")]
        result: Option<Value>,
        #[serde(default)]
        missing: bool,
    }

    #[derive(Deserialize)]
    struct FormCase {
        action: Inputs,
        scope: Value,
        shown: BTreeMap<String, String>,
        input: BTreeMap<String, String>,
        values: Option<Value>,
        changes: Option<Value>,
        merged: Option<Value>,
        invalid: Option<String>,
    }

    #[test]
    fn shared_cases_match_the_other_apps() {
        let cases: Cases =
            serde_json::from_str(include_str!("../../../Shared/editing-actions.cases.json"))
                .unwrap();
        assert!(!cases.evaluate.is_empty() && !cases.forms.is_empty());
        for case in &cases.evaluate {
            let expected = if case.missing {
                Err(Missing)
            } else {
                Ok(case.result.clone().unwrap())
            };
            assert_eq!(
                evaluate(&case.template, &case.scope),
                expected,
                "{}",
                case.template
            );
        }
        for case in &cases.forms {
            let mut form = Form::new(&case.action, &cases.choices, case.scope.clone());
            let keys: Vec<_> = form.fields.iter().map(|field| field.key.clone()).collect();
            let shown: BTreeMap<_, _> = keys
                .iter()
                .cloned()
                .zip(form.shown.iter().cloned())
                .collect();
            assert_eq!(shown, case.shown);
            for (key, text) in &case.input {
                let at = keys.iter().position(|name| name == key).unwrap();
                form.texts[at] = text.clone();
            }
            match form.result() {
                Err(label) => assert_eq!(Some(label), case.invalid.as_deref()),
                Ok(scope) => {
                    assert_eq!(case.invalid, None);
                    assert_eq!(Some(&scope["values"]), case.values.as_ref());
                    assert_eq!(Some(&scope["changes"]), case.changes.as_ref());
                    assert_eq!(Some(&scope["merged"]), case.merged.as_ref());
                }
            }
        }
    }

    #[test]
    fn every_menu_entry_can_be_drawn_and_sent() {
        let catalog = catalog();
        for menu in &catalog.menus {
            for name in menu.actions.iter().flatten() {
                assert!(catalog.action(name).is_some(), "{name}");
            }
        }
        for (name, action) in catalog.iter() {
            assert_ne!(action.send.is_some(), !action.buttons.is_empty(), "{name}");
            for field in action.inputs.fields.iter().chain(&action.inputs.extra) {
                let choices = field.items(&catalog.choices).len();
                assert_eq!(field.kind == FieldKind::Choice, choices > 0, "{name}");
            }
        }
        assert_eq!(accelerator("Mod+Shift+Enter"), "<Primary><Shift>Return");
        assert_eq!(accelerator("Alt+L"), "<Alt>l");
        assert_eq!(accelerator("F7"), "F7");
    }
}
