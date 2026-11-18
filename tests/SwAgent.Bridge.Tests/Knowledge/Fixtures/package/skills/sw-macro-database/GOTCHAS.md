# Gotchas

Things that cost somebody an afternoon.

## 1. The unversioned ProgID can point at the wrong SolidWorks

`GetObject(, "SldWorks.Application")` failed with error 429. Ask `ISldWorks.RevisionNumber` which
version answered.

## 2. The API is in metres, always

Recording the import dialog proved it:

```vb
boolstatus = Part.InsertCurveFilePoint(0, 0, -0.05)
Set doc = swApp.OpenDoc6(path, 1, 1, "", e, w) ' `OpenDoc6` here is inside a fence
## 99. Not a heading inside a fence
```

Radians for angles.

## 3. `InsertCurveFile` is on the document, not the feature manager

Calling it on `IFeatureManager` raises error 438. It is on IModelDoc2.InsertCurveFile.

## 4. A component's name

Every component has a name; read it with `GetName` or `Name2`, never by parsing the title.

## 5. A body's name

`IBody2.Name` is the body's own name, which a knit selects by.

## 10. Selecting an edge

Use IEntity.Select4 with a selection data object; an edge has no name for ``SelectByID2``.

## Constants

Not a gotcha: a level-2 heading without a number ends gotcha 10.
