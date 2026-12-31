"""
notebook_box: the research notebook's cells, run in a locked box.

  host.py  trusted, on the desk: starts the box, answers its requests for data, enforces the limits
  data.py  trusted: the only things a cell can read, as fixed read-only queries
  box.py   inside the box: runs the cells from the top and sends back what they made
  fno.py   inside the box: the `fno` a cell uses

The box has no network, no keys, no files of the desk and no way to place an order. It asks the host for data over
its own stdin and stdout, and the host answers three questions only: an index, a future, an option.
See docs/modules/research_notebook.md.
"""
